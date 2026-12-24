@file:Suppress("ktlint:standard:property-naming")

package eu.kanade.tachiyomi.source.model

import kotlinx.serialization.json.JsonObject
import java.io.Serializable
import kotlin.time.Instant

interface SChapter : Serializable {
    var url: String

    var name: String

    /**
     * Thumbnail image of the chapter, `null` if the source has none.
     *
     * 0.6.0: this and the other tachiyomix 1.7 members below have defaults here (the Mihon interface has none), so a
     * chapter class an extension built against an older API brings itself keeps working.
     *
     * @since tachiyomix 1.7
     */
    var thumbnail: Thumbnail?
        get() = null
        set(value) {}

    /**
     * Volume the chapter belongs to, in the same string format as [number] ("nan": unknown). The host does not store it.
     *
     * 0.6.1: this, [number], [language], [contentAccess], [note] and [stats] came into the extensions' library on
     * 2026-12-22; like the 1.7 members before them they have defaults here.
     *
     * @since tachiyomix 1.7
     */
    var volume: String?
        get() = "nan"
        set(value) {}

    var chapter_number: Float

    /**
     * Chapter number as text ("1", "1.5", "1a"), `null` for an unnumbered chapter, "nan" for an unknown one. The host
     * stores and orders by [chapter_number], which extensions keep setting.
     *
     * @since tachiyomix 1.7
     */
    var number: String?
        get() = "nan"
        set(value) {}

    var scanlator: String?

    /**
     * The scanlators as a list. Kept in [scanlator] (joined with ", "), which is what the host stores.
     *
     * @since tachiyomix 1.7
     */
    var scanlators: List<String>
        get() =
            scanlator
                ?.split(", ")
                ?.map { it.trim() }
                ?.filterNot { it.isBlank() }
                ?.distinct()
                .orEmpty()
        set(value) {
            scanlator = value.joinToString().ifEmpty { null }
        }

    var date_upload: Long

    /**
     * Language of the chapter as an IETF BCP 47 tag, `null` for the manga's language. The host does not store it.
     *
     * @since tachiyomix 1.7
     */
    var language: String?
        get() = null
        set(value) {}

    /**
     * Whether the chapter can be read now: open, unlocked by the user, locked (payment, waiting, sign-in or another
     * step is needed) or locked until a set time. Defaults to [ContentAccess.Open]. The host stores it and gives it
     * to the app with the chapter.
     *
     * @since tachiyomix 1.7
     */
    var contentAccess: ContentAccess
        get() = ContentAccess.Open
        set(value) {}

    /**
     * Free text of the source about the chapter (for example when it becomes available). The host does not store it.
     *
     * @since tachiyomix 1.7
     */
    var note: String?
        get() = null
        set(value) {}

    /**
     * Counts for the chapter. Defaults to [Stats] with all counts unknown. The host does not store them.
     *
     * @since tachiyomix 1.7
     */
    var stats: Stats
        get() = Stats()
        set(value) {}

    /**
     * Whether the chapter's pages come with music.
     *
     * @since tachiyomix 1.7
     */
    var hasMusic: Boolean
        get() = false
        set(value) {}

    /**
     * Extra metadata associated with the chapter.
     *
     * The JSON object is not visible to users and intended for internal or source-specific
     * purposes. Apps may define their own namespaced keys (e.g., `"mihon.*"`) for sources to populate.
     *
     * This allows apps to attach and ask for custom information without affecting the visible
     * chapter data.
     *
     * @since tachiyomix 1.6
     */
    var memo: JsonObject

    fun copyFrom(other: SChapter) {
        name = other.name
        url = other.url
        date_upload = other.date_upload
        volume = other.volume
        chapter_number = other.chapter_number
        number = other.number
        scanlator = other.scanlator
        language = other.language
        contentAccess = other.contentAccess
        note = other.note
        stats = other.stats
        hasMusic = other.hasMusic
        memo = other.memo
        thumbnail = other.thumbnail
    }

    /**
     * Thumbnail image of a chapter.
     *
     * @property url Absolute URL of the image.
     * @property aspectRatio Width divided by height of the image.
     * @since tachiyomix 1.7
     */
    class Thumbnail(
        val url: String,
        val aspectRatio: Double = 1.0,
    )

    /**
     * Counts for a chapter on the source. A count is `null` if the source does not provide it.
     *
     * @property views Number of times the chapter was viewed or read.
     * @property likes Number of likes the chapter received.
     * @since tachiyomix 1.7
     */
    data class Stats(
        val views: Long? = null,
        val likes: Long? = null,
    )

    /** @since tachiyomix 1.7 */
    sealed interface ContentAccess {
        /** Readable without unlocking. */
        data object Open : ContentAccess

        /** Unlocked by the user. */
        data object Unlocked : ContentAccess

        /** Needs unlocking before it can be read. */
        data object Locked : ContentAccess

        /** Locked, and unlocks on its own at [unlockAt]. */
        data class Scheduled(
            val unlockAt: Instant,
        ) : ContentAccess
    }

    companion object {
        fun create(): SChapter = SChapterImpl()
    }
}
