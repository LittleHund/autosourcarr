@file:Suppress("ktlint:standard:property-naming")

package eu.kanade.tachiyomi.source.model

import kotlinx.serialization.json.JsonObject
import suwayomi.tachidesk.manga.impl.util.lang.EMPTY

class SChapterImpl : SChapter {
    override lateinit var url: String

    override lateinit var name: String

    override var thumbnail: SChapter.Thumbnail? = null

    // 0.6.1: "nan" (unknown) is Mihon's default for volume and number.
    override var volume: String? = "nan"

    override var chapter_number: Float = -1f

    override var number: String? = "nan"

    override var scanlator: String? = null

    override var date_upload: Long = 0

    override var language: String? = null

    override var contentAccess: SChapter.ContentAccess = SChapter.ContentAccess.Open

    override var note: String? = null

    override var stats: SChapter.Stats = SChapter.Stats()

    override var hasMusic: Boolean = false

    override var memo: JsonObject = JsonObject.EMPTY
}
