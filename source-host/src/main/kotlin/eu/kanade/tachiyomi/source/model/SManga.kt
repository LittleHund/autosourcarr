@file:Suppress("ktlint:standard:property-naming")

package eu.kanade.tachiyomi.source.model

import kotlinx.serialization.json.JsonObject
import java.io.Serializable

interface SManga : Serializable {
    var url: String

    var title: String

    /**
     * Other titles the manga is known by (translations, romanizations). The host does not store them.
     *
     * 0.6.1: this, [language], [originalLanguage], [rating], [externalLinks], [extraInfo] and [stats] came into the
     * extensions' library on 2026-12-22; like the 1.7 members before them they have defaults here.
     *
     * @since tachiyomix 1.7
     */
    var altTitles: List<String>
        get() = emptyList()
        set(value) {}

    var thumbnail_url: String?

    /**
     * URL of the manga's banner image, `null` if the source has none.
     *
     * 0.6.0: this and the other tachiyomix 1.7 members below have defaults here (the Mihon interface has none), so a
     * manga class an extension built against an older API brings itself keeps working.
     *
     * @since tachiyomix 1.7
     */
    var banner: String?
        get() = null
        set(value) {}

    var artist: String?

    var author: String?

    var status: Int

    /**
     * Primary language of the manga as an IETF BCP 47 tag, `null` for the source's language.
     *
     * @since tachiyomix 1.7
     */
    var language: String?
        get() = null
        set(value) {}

    /**
     * Language the manga was first published in, as an IETF BCP 47 tag, `null` if unknown.
     *
     * @since tachiyomix 1.7
     */
    var originalLanguage: String?
        get() = null
        set(value) {}

    /**
     * Age-based content rating of the manga, `null` if unknown.
     *
     * @since tachiyomix 1.7
     */
    var contentRating: ContentRating?
        get() = null
        set(value) {}

    /**
     * The source's own rating of the manga, `null` if it has none.
     *
     * @since tachiyomix 1.7
     */
    var rating: Rating?
        get() = null
        set(value) {}

    var description: String?

    var genre: String?

    /**
     * The genres as a list. Kept in [genre] (joined with ", "), which is what the host stores.
     *
     * @since tachiyomix 1.7
     */
    var genres: List<String>
        get() =
            genre
                ?.split(", ")
                ?.map { it.trim() }
                ?.filterNot { it.isBlank() }
                ?.distinct()
                .orEmpty()
        set(value) {
            genre = value.joinToString().ifEmpty { null }
        }

    /**
     * Links to other sites about the manga. Defaults to an empty list.
     *
     * @since tachiyomix 1.7
     */
    var externalLinks: List<ExternalLink>
        get() = emptyList()
        set(value) {}

    /**
     * Labelled information about the manga that has no property of its own. Defaults to an empty list.
     *
     * @since tachiyomix 1.7
     */
    var extraInfo: List<ExtraInfo>
        get() = emptyList()
        set(value) {}

    /**
     * Ids of the manga on trackers, keyed by tracker. Defaults to an empty map.
     *
     * @since tachiyomix 1.7
     */
    var trackers: Map<Tracker, String>
        get() = emptyMap()
        set(value) {}

    /**
     * Counts for the whole manga. Defaults to [Stats] with all counts unknown.
     *
     * @since tachiyomix 1.7
     */
    var stats: Stats
        get() = Stats()
        set(value) {}

    /**
     * Preferred reading mode given by the source, `null` if it gives none.
     *
     * @since tachiyomix 1.7
     */
    var readingMode: ReadingMode?
        get() = null
        set(value) {}

    var update_strategy: UpdateStrategy

    var initialized: Boolean

    /**
     * Extra metadata associated with the manga.
     *
     * The JSON object is not visible to users and intended for internal or source-specific
     * purposes. Apps may define their own namespaced keys (e.g., `"mihon.*"`) for sources to populate.
     *
     * This allows apps to attach and ask for custom information without affecting the visible
     * manga data.
     *
     * @since tachiyomix 1.6
     */
    var memo: JsonObject

    fun copy() =
        create().also {
            it.url = url
            it.title = title
            it.altTitles = altTitles
            it.artist = artist
            it.author = author
            it.description = description
            it.genre = genre
            it.status = status
            it.thumbnail_url = thumbnail_url
            it.banner = banner
            it.language = language
            it.originalLanguage = originalLanguage
            it.contentRating = contentRating
            it.rating = rating
            it.externalLinks = externalLinks
            it.extraInfo = extraInfo
            it.trackers = trackers
            it.stats = stats
            it.readingMode = readingMode
            it.update_strategy = update_strategy
            it.initialized = initialized
            it.memo = memo
        }

    /**
     * Rating of a manga on the source.
     *
     * @property score Percentile score, between 0 and 100.
     * @property votes Number of ratings behind [score], `null` if unknown.
     * @since tachiyomix 1.7
     */
    class Rating(
        val score: Int,
        val votes: Int? = null,
    )

    /**
     * Link to another site about a manga.
     *
     * @property label What the link is.
     * @property url Absolute URL of the link.
     * @property language Language of the linked site as an IETF BCP 47 tag, `null` if unknown.
     * @since tachiyomix 1.7
     */
    class ExternalLink(
        val label: String,
        val url: String,
        val language: String? = null,
    )

    /**
     * Entry of [SManga.extraInfo].
     *
     * @property label What the value is.
     * @property value Value of the entry.
     * @since tachiyomix 1.7
     */
    class ExtraInfo(
        val label: String,
        val value: String,
    )

    /**
     * Counts for a manga on the source. A count is `null` if the source does not provide it.
     *
     * @property views Number of times the manga was viewed or read.
     * @property likes Number of likes the manga received.
     * @property followers Number of users following the manga.
     * @since tachiyomix 1.7
     */
    data class Stats(
        val views: Long? = null,
        val likes: Long? = null,
        val followers: Long? = null,
    )

    /**
     * Trackers a source can give the manga's id for in [SManga.trackers].
     *
     * @since tachiyomix 1.7
     */
    enum class Tracker {
        AniList,
        Bangumi,
        Comick,
        Hikka,
        Kitsu,
        MangaBaka,
        MangaUpdates,
        MyAnimeList,
        Shikimori,
        AnimePlanet,
        NovelUpdates,
    }

    /** @since tachiyomix 1.7 */
    enum class ContentRating {
        Everyone,
        Teen,
        Mature,
        Adults,
    }

    /** @since tachiyomix 1.7 */
    enum class ReadingMode {
        RightToLeft,
        LeftToRight,
        LongStrip,
    }

    companion object {
        const val UNKNOWN = 0
        const val ONGOING = 1
        const val COMPLETED = 2
        const val LICENSED = 3
        const val PUBLISHING_FINISHED = 4
        const val CANCELLED = 5
        const val ON_HIATUS = 6

        /**
         * The source stopped releasing the manga, while its publication goes on.
         *
         * @since tachiyomix 1.7
         */
        const val DROPPED = 7

        /**
         * The manga is announced but hasn't started publishing.
         *
         * @since tachiyomix 1.7
         */
        const val UPCOMING = 8

        fun create(): SManga = SMangaImpl()
    }
}
