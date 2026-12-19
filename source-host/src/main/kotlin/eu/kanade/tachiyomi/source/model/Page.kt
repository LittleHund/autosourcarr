package eu.kanade.tachiyomi.source.model

import android.net.Uri
import eu.kanade.tachiyomi.network.ProgressListener
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow

// 0.6.0: constructors as in tachiyomix 1.7 (Mihon): pages can be made without an index, the older
// (index, url, imageUrl, uri) form stays for extensions built against 1.4-1.6.
open class Page(
    val url: String = "",
    var imageUrl: String? = null,
    /**
     * Key of the music playing while this page is shown. The host does not play or download music; the value is kept
     * only so extensions can set it.
     *
     * @since tachiyomix 1.7
     */
    var musicKey: String? = null,
) : ProgressListener {
    private var legacyIndex: Int? = null

    /** Only set for a page made with an index; the host numbers pages by their position in the list. */
    open val index: Int
        get() = legacyIndex ?: error(LEGACY_ONLY)

    // Deprecated but can't be deleted due to extensions
    @Transient
    var uri: Uri? = null

    constructor(index: Int, url: String, imageUrl: String?, musicKey: String?) : this(url, imageUrl, musicKey) {
        legacyIndex = index
    }

    constructor(
        index: Int,
        url: String = "",
        imageUrl: String? = null,
        uri: Uri? = null,
    ) : this(url, imageUrl) {
        legacyIndex = index
        this.uri = uri
    }

    private val _progress = MutableStateFlow(0)
    val progress = _progress.asStateFlow()

    override fun update(
        bytesRead: Long,
        contentLength: Long,
        done: Boolean,
    ) {
        _progress.value =
            if (contentLength > 0) {
                (100 * bytesRead / contentLength).toInt()
            } else {
                -1
            }
    }

    private companion object {
        const val LEGACY_ONLY = "Only available for a Page made with an index, as before tachiyomix 1.7"
    }
}
