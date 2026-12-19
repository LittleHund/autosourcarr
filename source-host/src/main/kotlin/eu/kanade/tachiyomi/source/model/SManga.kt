@file:Suppress("ktlint:standard:property-naming")

package eu.kanade.tachiyomi.source.model

import kotlinx.serialization.json.JsonObject
import java.io.Serializable

interface SManga : Serializable {
    var url: String

    var title: String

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
     * Age-based content rating of the manga, `null` if unknown.
     *
     * @since tachiyomix 1.7
     */
    var contentRating: ContentRating?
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
     * Ids of the manga on trackers, keyed by tracker. Defaults to an empty map.
     *
     * @since tachiyomix 1.7
     */
    var trackers: Map<Tracker, String>
        get() = emptyMap()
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
            it.artist = artist
            it.author = author
            it.description = description
            it.genre = genre
            it.status = status
            it.thumbnail_url = thumbnail_url
            it.banner = banner
            it.contentRating = contentRating
            it.trackers = trackers
            it.readingMode = readingMode
            it.update_strategy = update_strategy
            it.initialized = initialized
            it.memo = memo
        }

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

        fun create(): SManga = SMangaImpl()
    }
}
