@file:Suppress("ktlint:standard:property-naming")

package eu.kanade.tachiyomi.source.model

import kotlinx.serialization.json.JsonObject
import java.io.Serializable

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

    var chapter_number: Float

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
        chapter_number = other.chapter_number
        scanlator = other.scanlator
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

    companion object {
        fun create(): SChapter = SChapterImpl()
    }
}
