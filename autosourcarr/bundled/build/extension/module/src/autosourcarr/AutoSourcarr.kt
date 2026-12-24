package eu.kanade.tachiyomi.extension.all.autosourcarr

import android.content.SharedPreferences
import androidx.preference.EditTextPreference
import androidx.preference.PreferenceScreen
import eu.kanade.tachiyomi.network.GET
import eu.kanade.tachiyomi.source.ConfigurableSource
import eu.kanade.tachiyomi.source.UnmeteredSource
import eu.kanade.tachiyomi.source.model.FilterList
import eu.kanade.tachiyomi.source.model.MangasPage
import eu.kanade.tachiyomi.source.model.Page
import eu.kanade.tachiyomi.source.model.SChapter
import eu.kanade.tachiyomi.source.model.SManga
import eu.kanade.tachiyomi.source.online.HttpSource
import keiyoushi.annotation.Source
import keiyoushi.utils.getPreferences
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.Interceptor
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import rx.Observable
import java.io.IOException
import java.io.InterruptedIOException
import java.security.SecureRandom

/**
 * One prebuilt extension, several servers (READ-1). build.gradle.kts declares one source per server slot
 * ("AutoSourcarr", "AutoSourcarr (2)", ...) with stable ids, like the Komga extension. Each slot keeps its own
 * address and device key in its source settings; nothing is baked into the release APK/JAR.
 *
 * 0.6.1: AutoSourcarr's "Connect Mihon" page opens autosourcarr://connect?s=<slot>&a=<address>&k=<key> (addressed to this
 * extension's package). The extension's AndroidManifest.xml gives that link to Keiyoushi's own UrlActivity, which starts
 * the reader's search inside this extension with the link as the query. Any page or app can open such a link, so the
 * search saves nothing: the slot it names answers one setup entry that shows the server, and only opening that entry's
 * "Confirm" chapter saves the address and key (see [offerConnect] and [confirmConnect]).
 *
 * The legacy per-instance builder (build-in-container.sh) may still bake slot 1's defaults into BuildAuth.kt.
 */
@Source
abstract class AutoSourcarr : HttpSource(), ConfigurableSource, UnmeteredSource {

    override val supportsLatest = true

    // Keiyoushi's per-source preferences ("source_<id>"), the same store the reader and the source host show as settings.
    private val preferences: SharedPreferences by lazy { getPreferences() }

    /** 1 for "AutoSourcarr", n for "AutoSourcarr (n)". */
    private val slot: Int
        get() = SLOT_SUFFIX.find(name)?.groupValues?.get(1)?.toIntOrNull() ?: 1

    // Read on every request so a changed address or key applies without restarting the reader.
    override val baseUrl: String
        get() = preferences.getString(PREF_ADDRESS, if (slot == 1) AUTOSOURCARR_DEFAULT_BASE_URL else "")!!
            .trim().removeSuffix("/")

    // The key lives under a __PRIVATE_ name, which Mihon leaves out of its backups (rules 9/11): a .tachibk synced to cloud
    // storage or imported elsewhere never carries it. A key saved by an older build under the plain name moves once.
    private val readerKey: String
        get() {
            preferences.getString(PREF_READER_KEY, null)?.let { return it.trim() }
            val legacy = preferences.getString(LEGACY_PREF_READER_KEY, null)
            if (legacy != null) {
                preferences.edit().putString(PREF_READER_KEY, legacy).remove(LEGACY_PREF_READER_KEY).apply()
                return legacy.trim()
            }
            return (if (slot == 1) AUTOSOURCARR_READER_API_KEY else "").trim()
        }

    /** The token-protected reader API when this slot has a key; the ordinary API (Docker-internal use) otherwise. */
    private val apiPrefix: String
        get() = if (readerKey.isNotEmpty()) READER_API_PREFIX else AUTOSOURCARR_API_PREFIX

    private fun origin(): HttpUrl? = baseUrl.toHttpUrlOrNull()

    private fun sameOrigin(target: HttpUrl, origin: HttpUrl?): Boolean =
        origin != null && target.scheme == origin.scheme && target.host == origin.host && target.port == origin.port

    override val client: OkHttpClient = network.client.newBuilder()
        // The slot's device key is added per request (never through the cached headers) and only for its own
        // server, so a changed key applies at once and other hosts never see it.
        .addInterceptor { chain ->
            val request = chain.request()
            val key = readerKey
            val keyed = if (key.isNotEmpty() && sameOrigin(request.url, origin())) {
                // Over plain http the key would cross the network readable and replayable: only to a local address.
                if (!request.url.isHttps && !isLocalHost(request.url.host)) {
                    throw java.io.IOException(
                        "Server $slot is set to http:// on ${request.url.host}: the reader key is only sent over https:// or to a local " +
                            "address. Change the server address to https://.",
                    )
                }
                request.newBuilder().header("X-AutoSourcarr-API-Key", key).build()
            } else {
                request
            }
            chain.proceed(keyed)
        }
        // 0.6.0: outside the preparing interceptor, so it sees that interceptor's final answer. HttpSource rejects non-2xx
        // responses before calling our parser, so the readable text for 401, 409, 502 and 503 has to be given here.
        .addInterceptor(ReaderStatusInterceptor({ baseUrl }, { apiPrefix }, { slot }))
        // HttpSource rejects non-2xx responses before calling our parser. Handle
        // the bounded catalogue-preparation protocol at the transport boundary.
        .addInterceptor(ReaderPreparingInterceptor({ baseUrl }, { apiPrefix }))
        // A network interceptor also runs on redirects. Never forward our custom
        // reader credential to an external image host or a different scheme/port.
        .addNetworkInterceptor { chain ->
            val request = chain.request()
            val origin = origin()
            val target = request.url
            val sameOrigin = origin != null && target.scheme == origin.scheme &&
                target.host == origin.host && target.port == origin.port
            val scoped = if (sameOrigin) request else request.newBuilder()
                .removeHeader("X-AutoSourcarr-API-Key")
                .build()
            chain.proceed(scoped)
        }
        .build()

    override fun setupPreferenceScreen(screen: PreferenceScreen) {
        // Position 0: address, position 1: device key (the source host's preference API addresses them by position).
        val addressPref = EditTextPreference(screen.context).apply {
            key = PREF_ADDRESS
            title = "Server $slot address"
            dialogTitle = "Server $slot address"
            dialogMessage = "AutoSourcarr's address as this device reaches it, for example https://autosourcarr.example.com"
            setDefaultValue(if (slot == 1) AUTOSOURCARR_DEFAULT_BASE_URL else "")
            summary = addressSummary(baseUrl)
            setOnPreferenceChangeListener { preference, value ->
                preference.summary = addressSummary((value as? String)?.trim() ?: "")
                true
            }
        }
        val keyPref = EditTextPreference(screen.context).apply {
            key = PREF_READER_KEY
            title = "Server $slot reader key"
            dialogTitle = "Server $slot reader key"
            dialogMessage = "A reader key from AutoSourcarr (Settings -> Security). Sent as X-AutoSourcarr-API-Key. " +
                "The \"Connect Mihon\" link AutoSourcarr shows with a new key fills in both values."
            setDefaultValue(if (slot == 1) AUTOSOURCARR_READER_API_KEY else "")
            summary = if (readerKey.isEmpty()) "Not set" else "Set"
            setOnPreferenceChangeListener { preference, value ->
                preference.summary = if ((value as? String).isNullOrBlank()) "Not set" else "Set"
                true
            }
        }
        screen.addPreference(addressPref)
        screen.addPreference(keyPref)
    }

    private fun endpoint(path: String): String {
        val address = baseUrl
        if (address.toHttpUrlOrNull() == null) {
            throw IOException("Set server $slot's address and reader key in the AutoSourcarr extension settings.")
        }
        return "$address$apiPrefix$path"
    }

    override fun popularMangaRequest(page: Int): Request =
        GET("${endpoint("/browse/popular")}?page=$page", headers)

    override fun popularMangaParse(response: Response): MangasPage = parseBrowse(response)

    override fun latestUpdatesRequest(page: Int): Request =
        GET("${endpoint("/browse/latest")}?page=$page", headers)

    override fun latestUpdatesParse(response: Response): MangasPage = parseBrowse(response)

    override fun searchMangaRequest(page: Int, query: String, filters: FilterList): Request {
        var sourceIds: Set<String> = emptySet()
        var languageSourceIds: Set<String>? = null
        var exactMatchCount: Int? = null
        var sort = "relevance"

        filters.forEach { filter ->
            when (filter) {
                is SourceFilter -> sourceIds = filter.sourceIds()
                is LanguageFilter -> languageSourceIds = filter.sourceIds()
                is MatchCountFilter -> exactMatchCount = filter.exact()
                is AutoSourcarrSortFilter -> sort = filter.value()
                else -> {}
            }
        }

        val selectedLanguages = languageSourceIds
        if (selectedLanguages != null && selectedLanguages.isEmpty()) {
            return GET("${endpoint("/search")}?q=__autosourcarr_no_enabled_language__&page=1&match_count=999999", headers)
        }

        val selectedSourceIds = when {
            selectedLanguages == null -> sourceIds
            sourceIds.isEmpty() -> selectedLanguages
            else -> sourceIds intersect selectedLanguages
        }
        if (sourceIds.isNotEmpty() && selectedLanguages != null && selectedSourceIds.isEmpty()) {
            return GET("${endpoint("/search")}?q=__autosourcarr_no_matching_source__&page=1&match_count=999999", headers)
        }

        val url = endpoint("/search").toHttpUrl().newBuilder()
            .addQueryParameter("q", query)
            .addQueryParameter("page", page.toString())
            .addQueryParameter("min_matches", "0")
            .addQueryParameter("sort", sort)
            .apply { exactMatchCount?.let { addQueryParameter("match_count", it.toString()) } }
            .apply { selectedSourceIds.forEach { addQueryParameter("sources", it) } }
            .build()
        return GET(url, headers)
    }

    override fun searchMangaParse(response: Response): MangasPage = parseBrowse(response)

    // 0.6.1: a "Connect Mihon" link arrives as a search (see the class comment); it is never sent to a server.
    override fun fetchSearchManga(page: Int, query: String, filters: FilterList): Observable<MangasPage> =
        if (query.startsWith(CONNECT_LINK)) {
            Observable.fromCallable { offerConnect(query) }
        } else {
            super.fetchSearchManga(page, query, filters)
        }

    // 0.6.1: the setup entry of a link is answered here; nothing about it is ever sent to a server.
    override fun fetchMangaDetails(manga: SManga): Observable<SManga> =
        if (manga.url.startsWith(SETUP_PREFIX)) {
            Observable.fromCallable { setupDetails(manga.url) }
        } else {
            super.fetchMangaDetails(manga)
        }

    override fun fetchChapterList(manga: SManga): Observable<List<SChapter>> =
        if (manga.url.startsWith(SETUP_PREFIX)) {
            Observable.fromCallable { setupChapters(manga.url) }
        } else {
            super.fetchChapterList(manga)
        }

    override fun fetchPageList(chapter: SChapter): Observable<List<Page>> =
        if (chapter.url.startsWith(SETUP_PREFIX)) {
            Observable.fromCallable { confirmConnect(chapter.url) }
        } else {
            super.fetchPageList(chapter)
        }

    /**
     * Answers a "Connect Mihon" link with one setup entry and saves nothing: any web page or app can open such a link,
     * so the address and key wait in memory (never in the preferences) until a person confirms them in the reader
     * ([confirmConnect]). The reader asks every slot of the extension, so a link for another slot answers nothing here.
     * The key is never logged and never part of a message; the entry shows its first 8 characters at most.
     */
    private fun offerConnect(link: String): MangasPage {
        // OkHttp reads http(s) addresses only: the link's values are read through a placeholder address.
        val values = "http://connect/?${link.substringAfter('?', "")}".toHttpUrlOrNull()
        if (values == null || values.queryParameter("s")?.toIntOrNull() != slot) {
            return MangasPage(emptyList(), false)
        }
        val typed = (values.queryParameter("a") ?: "").trim()
        val key = (values.queryParameter("k") ?: "").trim()
        // The same rule as the connect page: no blanks, control characters, user part, query or fragment, so the
        // text shown for confirmation cannot differ from the address that is saved and used.
        val url = if (typed.length <= 512 && CONNECT_ADDRESS_FORMAT.matches(typed)) typed.toHttpUrlOrNull() else null
        // Shown and saved in the parsed form, never as typed.
        val address = url?.toString()?.removeSuffix("/") ?: ""
        if (url == null || url.username.isNotEmpty() || url.password.isNotEmpty() || url.query != null || url.fragment != null) {
            throw IOException("$name: this link has no usable server address (http:// or https://). Create the code again in AutoSourcarr.")
        }
        if (!url.isHttps && !isLocalHost(url.host)) {
            throw IOException("$name: ${url.host} is http:// and not a local address, so the reader key would not be sent. Use the https:// address in AutoSourcarr.")
        }
        if (!READER_KEY_FORMAT.matches(key)) {
            throw IOException("$name: this link has no usable reader key. Create the code again in AutoSourcarr.")
        }
        val pending = PendingConnect(slot, address, key)
        val entry = SETUP_PREFIX + rememberConnect(pending)
        val offerTitle = setupTitle(pending)
        val offerText = setupText(pending)
        val offer = SManga.create().apply {
            this.url = entry
            title = offerTitle
            description = offerText
            // Not initialized: the reader asks for the details when the entry is opened.
            initialized = false
        }
        return MangasPage(listOf(offer), false)
    }

    /** The saved address when the link would put another one in its place, as scheme://host[:port]; null otherwise. */
    private fun replacedServer(pending: PendingConnect): String? {
        val current = baseUrl
        if (current.isEmpty() || current == pending.address) return null
        return current.toHttpUrlOrNull()?.let { originText(it) } ?: current
    }

    private fun setupTitle(pending: PendingConnect): String {
        val target = pending.address.toHttpUrlOrNull()?.let { originText(it) } ?: pending.address
        val replaced = replacedServer(pending)?.let { " This replaces the current server $it." } ?: ""
        return "Connect $name to $target?$replaced Open to confirm"
    }

    private fun setupText(pending: PendingConnect): String {
        val replaced = replacedServer(pending)?.let { "This replaces the current server $it (now: $baseUrl).\n" } ?: ""
        return "Nothing is saved yet.\n" +
            "Server $slot ($name) would use the address ${pending.address}\n" +
            "Reader key: ${pending.key.take(8)}\u2026 (only the beginning is shown)\n" +
            replaced +
            "\nOnly confirm when you opened the \"Connect Mihon\" code of your own AutoSourcarr yourself and this is its address. " +
            "To confirm, open the chapter \"$CONFIRM_CHAPTER\" below within ${SETUP_TTL_MS / 60_000L} minutes. " +
            "To cancel, go back: nothing changes."
    }

    /** The details of a setup entry: what would be saved, that it was saved, or that the entry is no longer in use. */
    private fun setupDetails(entry: String): SManga {
        val pending = pendingConnect(entry, slot)
        val detailTitle = when {
            pending == null -> "AutoSourcarr setup entry (not in use)"
            pending.saved -> "Connected $name to ${pending.address}"
            else -> setupTitle(pending)
        }
        val detailText = when {
            pending == null -> SETUP_OVER
            pending.saved -> "Connected to ${pending.address}. You can go back and open $name under Browse.\n\n" +
                "This was a setup entry, not a title: there is nothing to read here and you can remove it."
            else -> setupText(pending)
        }
        return SManga.create().apply {
            this.url = entry
            title = detailTitle
            description = detailText
            initialized = true
        }
    }

    /** One chapter while the entry waits for its confirmation; none before or after (a setup entry has nothing to read). */
    private fun setupChapters(entry: String): List<SChapter> {
        val pending = pendingConnect(entry, slot)
        if (pending == null || pending.saved) return emptyList()
        val confirm = SChapter.create().apply {
            this.url = entry
            this.name = CONFIRM_CHAPTER
            chapter_number = 1f
            date_upload = 0L
        }
        return listOf(confirm)
    }

    /**
     * The confirmation: a person opened the "Confirm" chapter of a setup entry. A reader may open a search result's
     * details by itself (Mihon does when one source answers one result), but never a chapter, so this is the only place
     * that saves the address and key of a link: the same two values the settings screen edits. There are no pages; the
     * outcome is told as the reader's message. The key is never logged and never part of a message.
     */
    private fun confirmConnect(entry: String): List<Page> {
        val pending = pendingConnect(entry, slot) ?: throw IOException(SETUP_OVER)
        synchronized(pending) {
            if (!pending.saved) {
                preferences.edit()
                    .putString(PREF_ADDRESS, pending.address)
                    .putString(PREF_READER_KEY, pending.key)
                    .remove(LEGACY_PREF_READER_KEY)
                    .apply()
                pending.saved = true
                pending.key = ""
            }
        }
        throw IOException("Connected to ${pending.address}. You can go back and open $name under Browse.")
    }

    /** The entry id of a catalogue entry (a number); a setup entry of a "Connect Mihon" link is not one. */
    private fun entryId(manga: SManga): String {
        if (manga.url.startsWith(SETUP_PREFIX)) {
            throw IOException(SETUP_OVER)
        }
        return manga.url
    }

    override fun mangaDetailsRequest(manga: SManga): Request =
        GET("${endpoint("/entries/${entryId(manga)}/refresh")}?fetch_details=true&fetch_chapters=false", headers)

    override fun mangaDetailsParse(response: Response): SManga =
        parseRefreshDto(readerJsonBody(response)).entry.toSManga(baseUrl, apiPrefix)

    override fun chapterListRequest(manga: SManga): Request =
        GET("${endpoint("/entries/${entryId(manga)}/refresh")}?fetch_details=false&fetch_chapters=true", headers)

    override fun chapterListParse(response: Response): List<SChapter> =
        parseRefreshDto(readerJsonBody(response)).chapters.map { it.toSChapter() }

    override fun pageListRequest(chapter: SChapter): Request =
        GET(endpoint("/chapters/${chapter.url}/pages"), headers)

    override fun pageListParse(response: Response): List<Page> =
        parsePagesDto(readerJsonBody(response)).pages.mapIndexed { index, url -> Page(index, imageUrl = absolute(baseUrl, url, apiPrefix)) }

    // Page images go through the same client, so the slot's key is added for its own server only.
    override fun imageRequest(page: Page): Request = GET(requireNotNull(page.imageUrl), headers)

    override fun imageUrlParse(response: Response): String = throw UnsupportedOperationException()

    override fun getMangaUrl(manga: SManga): String = "$baseUrl/api/v1/entries/${manga.url}"

    override fun getChapterUrl(chapter: SChapter): String = "$baseUrl/api/v1/chapters/${chapter.url}"

    private fun parseBrowse(response: Response): MangasPage {
        val dto = parseBrowseDto(readerJsonBody(response))
        return MangasPage(dto.items.map { it.toSManga(baseUrl, apiPrefix) }, dto.hasNextPage)
    }

    private fun readerJsonBody(response: Response): String {
        if (!response.isSuccessful) {
            if (response.code == 401) {
                throw IOException("AutoSourcarr server $slot refused the reader key (HTTP 401). Check this server's key in the extension settings.")
            }
            if (response.code == 503 && response.header("X-AutoSourcarr-Reader-State") == "preparing") {
                throw IOException("AutoSourcarr catalogue is busy or preparing this page. Retry shortly; requests already in progress are reused.")
            }
            throw IOException("AutoSourcarr reader API returned HTTP ${response.code}")
        }
        val text = response.body.string()
        val trimmed = text.trimStart()
        val looksHtml = trimmed.startsWith("<!doctype html", ignoreCase = true) ||
            trimmed.startsWith("<html", ignoreCase = true) ||
            (trimmed.startsWith("<") && text.contains("authelia", ignoreCase = true))
        if (looksHtml) {
            throw IOException(
                "AutoSourcarr reader API was intercepted by Authelia. " +
                    "Bypass only /api/reader/v1/ in Authelia; AutoSourcarr still validates its API key.",
            )
        }
        if (!trimmed.startsWith("{")) {
            throw IOException("AutoSourcarr reader API returned a non-JSON response")
        }
        return text
    }

    override fun getFilterList(): FilterList {
        val items = loadFilterSources()
            .filter { it.enabledLanguage && it.enabledSearch }

        val sourceChoices = items
            .groupBy { it.name to it.baseUrl }
            .map { (family, variants) ->
                SourceChoice(family.first, variants.map { it.sourceId }.toSet())
            }
            .sortedBy { it.label.lowercase() }

        val languageChoices = items
            .groupBy { it.lang.ifBlank { "unknown" } }
            .map { (lang, variants) ->
                LanguageCheckBox(
                    code = lang,
                    sourceIds = variants.map { it.sourceId }.toSet(),
                    label = languageLabel(lang),
                )
            }
            .sortedBy { it.code }

        return FilterList(
            SourceFilter(listOf(SourceChoice("All enabled sources", emptySet())) + sourceChoices),
            LanguageFilter(languageChoices),
            MatchCountFilter(sourceChoices.size),
            AutoSourcarrSortFilter(),
        )
    }

    private fun loadFilterSources(): List<SourceDto> {
        val now = System.currentTimeMillis()
        val cached = cachedFilterSources
        if (cached.isNotEmpty() && now - filterSourcesLoadedAt < FILTER_SOURCE_TTL_MS) {
            return cached
        }

        return try {
            val items = client.newCall(GET(endpoint("/sources"), headers)).execute().use { response ->
                if (!response.isSuccessful) throw Exception("Source list HTTP ${response.code}")
                parseSourcesDto(readerJsonBody(response)).items
            }
            cachedFilterSources = items
            filterSourcesLoadedAt = now
            items
        } catch (_: Exception) {
            cachedFilterSources
        }
    }

    private fun languageLabel(code: String): String = when (code.lowercase()) {
        "all" -> "All / multi-language"
        "en" -> "English"
        "ja" -> "Japanese"
        "ko" -> "Korean"
        "zh" -> "Chinese"
        "ru" -> "Russian"
        "vi" -> "Vietnamese"
        "fr" -> "French"
        "pl" -> "Polish"
        "id" -> "Indonesian"
        "tr" -> "Turkish"
        "it" -> "Italian"
        "es" -> "Spanish"
        "uk" -> "Ukrainian"
        "de" -> "German"
        "th" -> "Thai"
        "ro" -> "Romanian"
        "ms" -> "Malay"
        "sv" -> "Swedish"
        "no" -> "Norwegian"
        "nl" -> "Dutch"
        "pt" -> "Portuguese"
        "pt-br" -> "Portuguese (Brazil)"
        else -> code.ifBlank { "Unspecified" }
    }

    // Per server slot: each slot has its own catalogue sources.
    @Volatile
    private var cachedFilterSources: List<SourceDto> = emptyList()

    @Volatile
    private var filterSourcesLoadedAt: Long = 0L

    companion object {
        private const val FILTER_SOURCE_TTL_MS = 60_000L
        private const val READER_API_PREFIX = "/api/reader/v1"
        private const val PREF_ADDRESS = "autosourcarr_address"
        private const val PREF_READER_KEY = "__PRIVATE_autosourcarr_reader_key"
        private const val LEGACY_PREF_READER_KEY = "autosourcarr_reader_key"

        // 0.6.1: the link of AutoSourcarr's "Connect Mihon" page (the intent filter in AndroidManifest.xml).
        private const val CONNECT_LINK = "autosourcarr://connect"

        // The address of a setup entry and of its "Confirm" chapter: this prefix and a random token. Catalogue entries and
        // chapters are addressed by their numeric id, so the two can never be mistaken for each other.
        private const val SETUP_PREFIX = "autosourcarr-setup/"
        private const val SETUP_TTL_MS = 5L * 60_000L
        private const val SETUP_LIMIT = 40
        private const val CONFIRM_CHAPTER = "Confirm: save this server"
        private const val SETUP_OVER = "This was a setup entry of AutoSourcarr's \"Connect Mihon\" code. It was used already or " +
            "has expired, and it saves nothing. To connect, open the code in AutoSourcarr again. You can remove this entry."

        // Links waiting for their confirmation, by token: in memory only, gone when the reader closes.
        private val pendingConnects = LinkedHashMap<String, PendingConnect>()

        /** Keeps a link's values for [SETUP_TTL_MS] and answers their token; the same values asked again keep their token. */
        private fun rememberConnect(pending: PendingConnect): String =
            synchronized(pendingConnects) {
                val now = System.currentTimeMillis()
                val each = pendingConnects.entries.iterator()
                while (each.hasNext()) {
                    if (each.next().value.expires <= now) each.remove()
                }
                val known = pendingConnects.entries.firstOrNull {
                    !it.value.saved && it.value.slot == pending.slot && it.value.address == pending.address && it.value.key == pending.key
                }
                if (known != null) {
                    known.value.expires = now + SETUP_TTL_MS
                    known.key
                } else {
                    while (pendingConnects.size >= SETUP_LIMIT) {
                        pendingConnects.remove(pendingConnects.keys.first())
                    }
                    val bytes = ByteArray(12)
                    SecureRandom().nextBytes(bytes)
                    val token = bytes.joinToString("") { "%02x".format(it) }
                    pending.expires = now + SETUP_TTL_MS
                    pendingConnects[token] = pending
                    token
                }
            }

        /** The waiting (not expired) or saved values of a setup entry of this slot; null for any other address. */
        private fun pendingConnect(entry: String, slot: Int): PendingConnect? =
            synchronized(pendingConnects) {
                pendingConnects[entry.removePrefix(SETUP_PREFIX)]
                    ?.takeIf { it.slot == slot && (it.saved || it.expires > System.currentTimeMillis()) }
            }

        /** scheme://host[:port] of an address: the part a person checks before confirming. */
        private fun originText(url: HttpUrl): String {
            val host = if (url.host.contains(':')) "[${url.host}]" else url.host
            val port = if (url.port != HttpUrl.defaultPort(url.scheme)) ":${url.port}" else ""
            return "${url.scheme}://$host$port"
        }

        // What AutoSourcarr accepts as a reader key: its own device keys (asr_ and 64 hex digits) and a 0.5.x key.
        private val READER_KEY_FORMAT = Regex("""^[A-Za-z0-9._~-]{32,256}$""")
        private val CONNECT_ADDRESS_FORMAT = Regex("""^https?://[^\s/?#@\p{Cntrl}]+(/[^\s?#\p{Cntrl}]*)?$""")

        /** Hosts a plain-http key may go to: loopback, private and link-local addresses, single-label and local names. */
        internal fun isLocalHost(host: String): Boolean {
            val name = host.lowercase().trimEnd('.')
            if (name == "localhost" || (!name.contains('.') && !name.contains(':'))) return true
            if (listOf(".local", ".lan", ".home", ".internal", ".localdomain", ".home.arpa").any { name.endsWith(it) }) return true
            val parts = name.split('.')
            val numbers = parts.mapNotNull { it.toIntOrNull() }
            if (parts.size == 4 && numbers.size == 4) {
                val first = numbers[0]
                val second = numbers[1]
                return first == 10 || first == 127 || (first == 172 && second in 16..31) || (first == 192 && second == 168) ||
                    (first == 169 && second == 254) || (first == 100 && second in 64..127)
            }
            if (name.contains(':')) return name == "::1" || name.startsWith("fc") || name.startsWith("fd") || name.startsWith("fe80")
            return false
        }

        private fun addressSummary(address: String): String {
            if (address.isEmpty()) return "Not set"
            val url = address.toHttpUrlOrNull() ?: return address
            return if (!url.isHttps && !isLocalHost(url.host)) "$address (http to a non-local address: the reader key is not sent; use https://)" else address
        }
        private val SLOT_SUFFIX = Regex("""\((\d+)\)$""")
    }
}

/** 0.6.1: the address and key of a "Connect Mihon" link while they wait for the confirmation in the reader. */
private class PendingConnect(val slot: Int, val address: String, key: String) {
    // Emptied once it is saved: from then on only the settings hold it.
    @Volatile
    var key: String = key

    @Volatile
    var expires: Long = 0L

    @Volatile
    var saved: Boolean = false
}

/**
 * 0.6.0: turns this server's 401, 409, 502 and 503 answers into a message the reader app shows instead of "HTTP error 503".
 * Only for calls to the slot's own address and API prefix; the server's short JSON "detail" is used when there is one.
 */
internal class ReaderStatusInterceptor(
    private val baseUrl: () -> String,
    private val apiPrefix: () -> String,
    private val slot: () -> Int,
) : Interceptor {
    override fun intercept(chain: Interceptor.Chain): Response {
        val request = chain.request()
        val response = chain.proceed(request)
        if (response.code != 401 && response.code != 409 && response.code != 502 && response.code != 503) return response
        val origin = baseUrl().toHttpUrlOrNull() ?: return response
        val target = request.url
        val pathPrefix = origin.encodedPath.trimEnd('/') + apiPrefix().trimEnd('/') + "/"
        if (target.scheme != origin.scheme || target.host != origin.host || target.port != origin.port ||
            !target.encodedPath.startsWith(pathPrefix)
        ) {
            return response
        }
        val code = response.code
        val preparing = response.header("X-AutoSourcarr-Reader-State") == "preparing"
        // A reverse proxy's own error page is not JSON: then only the status decides the text.
        val detail = try {
            (MiniJson.parseObject(response.peekBody(4096L).string())["detail"] as? String)?.trim()
                ?.takeIf { it.isNotEmpty() && it.length <= 300 }
        } catch (_: Exception) {
            null
        }
        response.close()
        throw IOException(
            when {
                code == 401 -> "AutoSourcarr server ${slot()} refused the reader key (HTTP 401). Check this server's key in the extension settings."
                preparing -> "AutoSourcarr catalogue is busy or preparing this page. Retry shortly; requests already in progress are reused."
                detail != null -> "AutoSourcarr: $detail (HTTP $code)"
                code == 409 -> "AutoSourcarr cannot serve this right now: no enabled source provides it (HTTP 409)."
                code == 502 -> "AutoSourcarr or its reverse proxy answered HTTP 502. If AutoSourcarr is running, the source did not " +
                    "answer; see its error list."
                else -> "AutoSourcarr is busy or not ready (HTTP 503). Try again shortly."
            },
        )
    }
}

/** Only poll our own in-progress catalogue job; never retry website failures. */
internal class ReaderPreparingInterceptor(
    private val baseUrl: () -> String,
    private val apiPrefix: () -> String,
) : Interceptor {
    constructor(baseUrl: () -> String, apiPrefix: String) : this(baseUrl, { apiPrefix })

    override fun intercept(chain: Interceptor.Chain): Response {
        val request = chain.request()
        val origin = baseUrl().toHttpUrlOrNull() ?: return chain.proceed(request)
        val target = request.url
        val pathPrefix = origin.encodedPath.trimEnd('/') + apiPrefix().trimEnd('/')
        val eligible = request.method == "GET" &&
            target.scheme == origin.scheme && target.host == origin.host && target.port == origin.port &&
            target.encodedPath in setOf(
                "$pathPrefix/browse/popular", "$pathPrefix/browse/latest", "$pathPrefix/search",
            )
        var followups = 0
        while (true) {
            checkCancelled(chain)
            val response = chain.proceed(request)
            // A redirect to another URL must not be mistaken for the same job.
            // Unmarked 503s, CAPTCHA/WAF responses and non-reader paths pass through.
            if (!eligible || response.request.url != request.url || response.code != 503 ||
                response.header("X-AutoSourcarr-Reader-State") != "preparing"
            ) {
                return response
            }
            val delaySeconds = response.header("Retry-After")?.trim()?.toLongOrNull()?.coerceIn(1L, 3L) ?: 3L
            response.close()
            checkCancelled(chain)
            if (followups >= 2) {
                throw IOException(
                    "AutoSourcarr is still preparing this catalogue page. " +
                        "Try again shortly; its existing background request is reused.",
                )
            }
            followups += 1
            val deadline = System.nanoTime() + delaySeconds * 1_000_000_000L
            while (System.nanoTime() < deadline) {
                checkCancelled(chain)
                val remainingMillis = ((deadline - System.nanoTime()) / 1_000_000L).coerceAtLeast(1L)
                try {
                    Thread.sleep(minOf(remainingMillis, 100L))
                } catch (_: InterruptedException) {
                    Thread.currentThread().interrupt()
                    throw InterruptedIOException("AutoSourcarr catalogue request was interrupted")
                }
            }
        }
    }

    private fun checkCancelled(chain: Interceptor.Chain) {
        if (chain.call().isCanceled() || Thread.currentThread().isInterrupted) {
            throw InterruptedIOException("AutoSourcarr catalogue request was cancelled")
        }
    }
}
