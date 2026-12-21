package autosourcarr.host

import eu.kanade.tachiyomi.network.GET
import eu.kanade.tachiyomi.network.NetworkHelper
import eu.kanade.tachiyomi.source.Source
import eu.kanade.tachiyomi.source.SourceFactory
import io.github.oshai.kotlinlogging.KotlinLogging
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import suwayomi.tachidesk.manga.impl.util.PackageTools
import uy.kohesive.injekt.Injekt
import uy.kohesive.injekt.api.get
import java.io.File
import java.nio.file.Path
import java.security.MessageDigest
import java.util.zip.ZipEntry
import java.util.zip.ZipInputStream
import java.util.zip.ZipOutputStream
import kotlin.io.path.absolutePathString

/**
 * Installs, loads and removes Tachiyomi/Mihon extension APKs without a database (port of Suwayomi's
 * Extension.installExtension / setupJar / extractAssetsFromApk). The list of installed extensions is
 * installed.json in the extensions folder; each extension is <pkg>-v<version>.jar next to it.
 */
class ExtensionStore(
    private val root: File,
) {
    private val logger = KotlinLogging.logger {}
    private val json = Json { ignoreUnknownKeys = true; prettyPrint = true }
    private val gate = Any()

    // 0.6.0: one lock for install, reload and uninstall. They share the <jar>.tmp/.assets paths, the class-loader map
    // and the source registry, so two of them on one package (or an install during a user-agent reload) must not overlap.
    private val operations = java.util.concurrent.locks.ReentrantLock()

    private fun <T> exclusive(block: () -> T): T {
        operations.lock()
        try {
            return block()
        } finally {
            operations.unlock()
        }
    }
    private val installed = linkedMapOf<String, InstalledExtension>()

    // 0.6.0: per package, the sources its last load left out (see load and loadNote).
    private val skippedSources = java.util.concurrent.ConcurrentHashMap<String, String>()
    private val index = File(root, "installed.json")

    // Set when installed.json could not be read: nothing may rewrite it from the partial list in memory (every other
    // install record would be lost). The damaged file is kept next to it for the person to inspect.
    @Volatile
    var indexError: String? = null
        private set

    @Serializable
    data class InstalledExtension(
        val pkg: String,
        val name: String,
        val versionName: String,
        val versionCode: Int,
        val libVersion: String,
        val className: String,
        val jar: String,
        val lang: String,
        val contentWarning: Int,
        val signatureSha256: String? = null,
        val apkUrl: String? = null,
        val sourceIds: List<String> = emptyList(),
        val loadError: String? = null,
    )

    fun installed(): List<InstalledExtension> = synchronized(gate) { installed.values.toList() }

    /** Loads every extension of installed.json; one broken extension never stops the others. */
    fun loadInstalled(): Unit = exclusive { loadInstalledLocked() }

    private fun loadInstalledLocked() {
        val saved =
            if (!index.isFile) {
                emptyList()
            } else {
                try {
                    json.decodeFromString<List<InstalledExtension>>(index.readText())
                } catch (error: Exception) {
                    val copy = File(root, "installed.json.damaged-${System.currentTimeMillis()}")
                    runCatching { index.copyTo(copy, overwrite = false) }
                    val message =
                        "installed.json cannot be read (${error.message ?: error.javaClass.simpleName}); a copy is in ${copy.name}. " +
                            "Installs and removals are refused until it is repaired or removed."
                    indexError = message
                    logger.error(error) { message }
                    emptyList()
                }
            }
        for (extension in saved) {
            val loaded =
                try {
                    val ids = load(extension.pkg, File(root, extension.jar).toPath(), extension.className, extension.contentWarning)
                    extension.copy(sourceIds = ids.map { it.toString() }, loadError = null)
                } catch (error: Throwable) {
                    logger.warn(error) { "Extension ${extension.pkg} could not be loaded" }
                    extension.copy(loadError = error.message ?: error.javaClass.simpleName)
                }
            synchronized(gate) { installed[loaded.pkg] = loaded }
        }
    }

    /** Downloads an APK and installs it (an update replaces the installed version). */
    fun installFromUrl(
        apkUrl: String,
        expectedSha256: String? = null,
    ): InstalledExtension {
        indexError?.let { throw IllegalStateException(it) }
        val client = Injekt.get<NetworkHelper>().client
        root.mkdirs()
        val download = File.createTempFile("extension-", ".apk", root)
        try {
            client.newCall(GET(apkUrl)).execute().use { response ->
                if (!response.isSuccessful) throw IllegalStateException("Download failed: HTTP ${response.code} for $apkUrl")
                download.outputStream().use { output -> response.body.byteStream().copyTo(output) }
            }
            if (expectedSha256 != null && !expectedSha256.equals(sha256(download), ignoreCase = true)) {
                throw IllegalStateException("The downloaded APK does not match the expected SHA-256")
            }
            return installApk(download, apkUrl)
        } finally {
            download.delete()
        }
    }

    fun installApk(
        apk: File,
        apkUrl: String? = null,
    ): InstalledExtension = exclusive { installApkLocked(apk, apkUrl) }

    private fun installApkLocked(
        apk: File,
        apkUrl: String?,
    ): InstalledExtension {
        indexError?.let { throw IllegalStateException(it) }
        val info = PackageTools.getPackageInfo(apk.toPath())
        val pkg = info.packageName
        val features = info.reqFeatures.orEmpty().mapNotNull { it.name }
        if (PackageTools.EXTENSION_FEATURE !in features) throw IllegalArgumentException("This file is not a Tachiyomi extension")
        // 0.6.0: only a library older than the host knows is refused. A newer one is loaded anyway (owner decision
        // 2026-12-21) with a note (loadNote); when it needs a part the host lacks, loading or the call says which.
        // Compared as integers: "1.10" is newer than "1.6", which the decimal comparison used before got wrong.
        val libVersion = info.versionName.substringBeforeLast('.')
        val libMajor = libVersion.substringBefore('.').toIntOrNull()
        val libMinor = libVersion.substringAfter('.', "").toIntOrNull()
        if (libMajor == null || libMinor == null || libMajor < LIB_MAJOR_KNOWN || (libMajor == LIB_MAJOR_KNOWN && libMinor < LIB_MINOR_OLDEST)) {
            throw IllegalArgumentException(
                "Extension library $libVersion is not supported ($LIB_MAJOR_KNOWN.$LIB_MINOR_OLDEST or newer)",
            )
        }
        val meta = info.applicationInfo.metaData
        val contentWarning =
            listOf(PackageTools.METADATA_CONTENT_WARNING, PackageTools.METADATA_NSFW)
                .firstNotNullOfOrNull { key -> meta.getString(key)?.toIntOrNull()?.takeIf { it != 0 } } ?: 0
        val sourceClass = meta.getString(PackageTools.METADATA_SOURCE_CLASS)?.trim() ?: throw IllegalArgumentException("The extension names no source class")
        val className = if (sourceClass.startsWith(".")) pkg + sourceClass else sourceClass
        val name =
            meta.getString(PackageTools.METADATA_NAME)
                ?: info.applicationInfo.nonLocalizedLabel?.toString()?.substringAfter("Tachiyomi: ")
                ?: pkg
        // tachiyomix.extensionLib may be a resource reference ("{4:...}") in the parsed manifest: use the version prefix then.
        val libLabel =
            meta.getString(PackageTools.METADATA_EXTENSION_LIB)?.takeIf { Regex("""^\d+(\.\d+)?$""").matches(it) && it != "0" }
                ?: info.versionName.substringBeforeLast('.')

        val jarName = "$pkg-v${info.versionName}.jar"
        val jar = File(root, jarName).toPath()
        val previous = synchronized(gate) { installed[pkg] }
        if (previous != null && previous.jar == jarName && previous.loadError == null) {
            throw IllegalStateException("$name ${info.versionName} is already installed")
        }
        val temporary = File(root, "$jarName.tmp").toPath()
        PackageTools.dex2jar(apk.toPath(), temporary)
        addAssets(apk, temporary.toFile())

        // Unload the old version before the new jar takes its place; a new version that cannot be placed or loaded
        // loads the old one again (as installJar does), so the package never stays registered with no sources.
        if (previous != null) unload(previous)
        fun restorePrevious() {
            if (previous == null || previous.jar == jarName) return
            runCatching { load(pkg, File(root, previous.jar).toPath(), previous.className, previous.contentWarning) }
                .onFailure { failure ->
                    logger.warn(failure) { "The previous version of $pkg could not be loaded again" }
                    synchronized(gate) { installed[pkg] = previous.copy(loadError = failure.message ?: failure.javaClass.simpleName) }
                }
        }
        if (jar.toFile().exists()) jar.toFile().delete()
        if (!temporary.toFile().renameTo(jar.toFile())) {
            temporary.toFile().delete()
            restorePrevious()
            throw IllegalStateException("The extension jar could not be placed in the extensions folder")
        }
        val ids =
            try {
                load(pkg, jar, className, contentWarning)
            } catch (error: Throwable) {
                PackageTools.jarLoaderMap.remove(jar.absolutePathString())?.close()
                jar.toFile().delete()
                restorePrevious()
                throw error
            }
        val langs = ids.mapNotNull { SourceRegistry.get(it)?.source?.lang }.toSet()
        val result =
            InstalledExtension(
                pkg = pkg, name = name, versionName = info.versionName, versionCode = info.versionCode, libVersion = libLabel,
                className = className, jar = jarName, lang = if (langs.size == 1) langs.first() else if (langs.isEmpty()) "" else "all",
                contentWarning = contentWarning, signatureSha256 = PackageTools.getSignatureHash(info), apkUrl = apkUrl,
                sourceIds = ids.map { it.toString() },
            )
        synchronized(gate) {
            installed[pkg] = result
            save()
        }
        if (previous != null && previous.jar != jarName) File(root, previous.jar).delete()
        return result
    }

    /** The jar an installed package runs from (the dex2jar output plus the APK's assets), or null. */
    fun jarFile(pkg: String): File? {
        val extension = synchronized(gate) { installed[pkg] } ?: return null
        return File(root, extension.jar).takeIf { it.isFile }
    }

    /**
     * Replaces the jar of an installed package with a repaired or restored jar (AutoSourcarr source repair). The
     * installed.json entry keeps the APK's metadata (name, version, class, content warning, signature); only the jar
     * file changes. The new jar is <pkg>-v<version>-<sha256 prefix>.jar, so it never shares a path (and class loader)
     * with the jar it replaces. When the new jar does not load, the previous jar is loaded again and the error thrown.
     */
    fun installJar(
        pkg: String,
        upload: File,
    ): InstalledExtension = exclusive { installJarLocked(pkg, upload) }

    private fun installJarLocked(
        pkg: String,
        upload: File,
    ): InstalledExtension {
        indexError?.let { throw IllegalStateException(it) }
        val previous = synchronized(gate) { installed[pkg] } ?: throw NoSuchElementException("$pkg is not installed")
        val hasMain =
            try {
                java.util.zip.ZipFile(upload).use { zip -> zip.getEntry(previous.className.replace('.', '/') + ".class") != null }
            } catch (error: java.util.zip.ZipException) {
                throw IllegalArgumentException("The upload is not a jar: ${error.message}")
            }
        if (!hasMain) throw IllegalArgumentException("The jar does not contain the source class ${previous.className}")
        val jarName = "$pkg-v${previous.versionName}-${sha256(upload).take(12)}.jar"
        if (jarName == previous.jar && previous.loadError == null) return previous
        val jar = File(root, jarName)
        val temporary = File(root, "$jarName.tmp")
        upload.copyTo(temporary, overwrite = true)
        unload(previous)
        if (jar.exists()) jar.delete()
        if (!temporary.renameTo(jar)) {
            temporary.delete()
            runCatching { load(pkg, File(root, previous.jar).toPath(), previous.className, previous.contentWarning) }
            throw IllegalStateException("The jar could not be placed in the extensions folder")
        }
        val ids =
            try {
                load(pkg, jar.toPath(), previous.className, previous.contentWarning)
            } catch (error: Throwable) {
                PackageTools.jarLoaderMap.remove(jar.toPath().absolutePathString())?.close()
                jar.delete()
                runCatching { load(pkg, File(root, previous.jar).toPath(), previous.className, previous.contentWarning) }
                    .onFailure { logger.warn(it) { "The previous jar of $pkg could not be loaded again" } }
                throw error
            }
        val result = previous.copy(jar = jarName, sourceIds = ids.map { it.toString() }, loadError = null)
        synchronized(gate) {
            installed[pkg] = result
            save()
        }
        if (previous.jar != jarName) File(root, previous.jar).delete()
        return result
    }

    /** Rebuilds the sources of one package (after a preference change). */
    fun reload(pkg: String): Unit =
        exclusive {
            val extension = synchronized(gate) { installed[pkg] } ?: return@exclusive
            val ids = load(pkg, File(root, extension.jar).toPath(), extension.className, extension.contentWarning)
            // 0.6.0: a successful reload is the current state: an error left by an earlier failed reload (or by the
            // start) is cleared and the source ids follow the sources just built. In memory, like loadInstalled.
            synchronized(gate) {
                installed[pkg]?.takeIf { it.jar == extension.jar }?.let {
                    installed[pkg] = it.copy(sourceIds = ids.map { id -> id.toString() }, loadError = null)
                }
            }
        }

    /** Rebuilds every package's sources; answers the packages that failed (logged, and kept as their loadError). */
    fun reloadAll(): Map<String, String> {
        val failures = linkedMapOf<String, String>()
        for (extension in installed()) {
            try {
                reload(extension.pkg)
            } catch (error: Throwable) {
                val message = error.message ?: error.javaClass.simpleName
                logger.warn(error) { "Extension ${extension.pkg} could not be reloaded" }
                failures[extension.pkg] = message
                synchronized(gate) { installed[extension.pkg]?.let { installed[extension.pkg] = it.copy(loadError = message) } }
            }
        }
        return failures
    }

    fun uninstall(pkg: String): Boolean =
        exclusive {
            indexError?.let { throw IllegalStateException(it) }
            val extension = synchronized(gate) { installed.remove(pkg)?.also { save() } } ?: return@exclusive false
            unload(extension)
            File(root, extension.jar).delete()
            true
        }

    private fun unload(extension: InstalledExtension) {
        skippedSources.remove(extension.pkg)
        SourceRegistry.unregisterPackage(extension.pkg)
        PackageTools.jarLoaderMap.remove(File(root, extension.jar).toPath().absolutePathString())?.close()
    }

    private fun load(
        pkg: String,
        jar: Path,
        className: String,
        contentWarning: Int,
    ): List<Long> {
        // 0.6.0: a class or member the host lacks surfaces here as a linkage error (an Error) or inside the reflection
        // exception of the constructor call. It becomes the clear "needs a newer AutoSourcarr" load error; other
        // failures pass unchanged. Only these kinds are caught: never out of memory or a stack overflow.
        val sources: List<Source> =
            try {
                when (val instance = runBlocking { PackageTools.loadExtensionSources(jar, className) }) {
                    is Source -> listOf(instance)
                    is SourceFactory -> instance.createSources()
                    else -> throw IllegalStateException("Unknown source class type ${instance.javaClass.name}")
                }
            } catch (error: ClassNotFoundException) {
                // The extension's own entry class is not an API part.
                if (error.message == className) throw IllegalStateException("The extension jar does not contain its source class $className", error)
                throw ExtensionApiMismatch.of(error) ?: error
            } catch (error: ReflectiveOperationException) {
                throw ExtensionApiMismatch.of(error) ?: error
            } catch (error: LinkageError) {
                throw ExtensionApiMismatch.of(error) ?: error
            }
        // 0.6.0: one source of a multi-source extension that cannot be read (its id, name or language fails) is left out
        // with a note; the others are registered. When none is usable the first failure is the load error.
        val usable = mutableListOf<Pair<Long, Source>>()
        val skipped = mutableListOf<String>()
        var firstFailure: Throwable? = null
        for (source in sources) {
            val failure: Throwable =
                try {
                    val id = source.id
                    val label = "${source.name} (${source.lang})"
                    usable += id to source
                    logger.debug { "Loaded source $label of $pkg" }
                    continue
                } catch (error: LinkageError) {
                    ExtensionApiMismatch.of(error) ?: error
                } catch (error: RuntimeException) {
                    error
                }
            logger.warn(failure) { "A source of $pkg (${source.javaClass.name}) could not be loaded" }
            skipped += "${source.javaClass.simpleName}: ${failure.message ?: failure.javaClass.simpleName}"
            if (firstFailure == null) firstFailure = failure
        }
        if (usable.isEmpty()) firstFailure?.let { throw it }
        SourceRegistry.unregisterPackage(pkg)
        usable.forEach { (_, source) -> SourceRegistry.register(source, pkg, contentWarning) }
        if (skipped.isEmpty()) {
            skippedSources.remove(pkg)
        } else {
            skippedSources[pkg] = "${skipped.size} of ${sources.size} sources not loaded: ${skipped.take(3).joinToString("; ")}".take(600)
        }
        return usable.map { it.first }
    }

    /**
     * 0.6.0: what a person should know about an extension that did load: it declares a newer extension library than
     * this host knows, or some of its sources were left out. Null when there is nothing to say. In memory only.
     */
    fun loadNote(extension: InstalledExtension): String? {
        val parts = extension.libVersion.split('.')
        val major = parts[0].toIntOrNull()
        val minor = parts.getOrNull(1)?.toIntOrNull() ?: 0
        val newer =
            if (major != null && (major > LIB_MAJOR_KNOWN || (major == LIB_MAJOR_KNOWN && minor > LIB_MINOR_KNOWN))) {
                "Built for extension library ${extension.libVersion}, newer than this AutoSourcarr knows ($LIB_MAJOR_KNOWN.$LIB_MINOR_KNOWN). " +
                    "It was loaded anyway; a function that needs a newer part will say so."
            } else {
                null
            }
        return listOfNotNull(newer, skippedSources[extension.pkg]).joinToString(" ").ifEmpty { null }
    }

    private fun save() {
        indexError?.let { throw IllegalStateException(it) }
        val temporary = File(root, "installed.json.tmp")
        temporary.writeText(json.encodeToString(installed.values.toList()))
        if (!temporary.renameTo(index)) {
            // A rename over an existing file can fail: replace it, and never leave the index missing silently.
            if (!index.delete() && index.exists()) throw java.io.IOException("installed.json could not be replaced")
            if (!temporary.renameTo(index)) throw java.io.IOException("installed.json could not be written; the new list is in ${temporary.name}")
        }
    }

    /** Extensions read their assets from the class path, so the APK's assets/ go into the jar (Suwayomi does the same). */
    private fun addAssets(
        apk: File,
        jar: File,
    ) {
        // 0.6.0: bounded. This reads the APK's local headers, which the app's upload check did not compare with the sizes it
        // checked, so an entry is read only up to a limit (32 MiB each, 64 MiB together) instead of whatever it inflates to.
        val assets = linkedMapOf<String, ByteArray>()
        var total = 0L
        ZipInputStream(apk.inputStream()).use { zip ->
            generateSequence { zip.nextEntry }.forEach { entry ->
                if (entry.name.startsWith("assets/") && !entry.isDirectory) {
                    val bytes = zip.readNBytes(MAX_ASSET_BYTES + 1)
                    total += bytes.size
                    if (bytes.size > MAX_ASSET_BYTES || total > MAX_ASSETS_TOTAL_BYTES) {
                        jar.delete()
                        throw IllegalArgumentException("The extension's assets are too large to install")
                    }
                    assets[entry.name] = bytes
                }
            }
        }
        val merged = File(jar.parentFile, jar.name + ".assets")
        ZipInputStream(jar.inputStream()).use { input ->
            ZipOutputStream(merged.outputStream()).use { output ->
                val names = HashSet<String>()
                generateSequence { input.nextEntry }.forEach { entry ->
                    if (!entry.name.startsWith("META-INF/") && names.add(entry.name)) {
                        output.putNextEntry(ZipEntry(entry.name))
                        input.copyTo(output)
                        output.closeEntry()
                    }
                }
                for ((name, bytes) in assets) {
                    if (names.add(name)) {
                        output.putNextEntry(ZipEntry(name))
                        output.write(bytes)
                        output.closeEntry()
                    }
                }
            }
        }
        jar.delete()
        merged.renameTo(jar)
    }

    private fun sha256(file: File): String {
        val digest = MessageDigest.getInstance("SHA-256")
        file.inputStream().use { input ->
            val buffer = ByteArray(64 * 1024)
            while (true) {
                val read = input.read(buffer)
                if (read < 0) break
                digest.update(buffer, 0, read)
            }
        }
        return digest.digest().joinToString("") { "%02x".format(it) }
    }

    private companion object {
        const val MAX_ASSET_BYTES = 32 * 1024 * 1024
        const val MAX_ASSETS_TOTAL_BYTES = 64L * 1024 * 1024

        // 0.6.0: the extension libraries this host was written against, 1.3 to 1.6 (PackageTools.LIB_VERSION_MIN/MAX), as
        // integers. Older than 1.3 is refused; newer than 1.6 is loaded with a note.
        const val LIB_MAJOR_KNOWN = 1
        const val LIB_MINOR_OLDEST = 3
        const val LIB_MINOR_KNOWN = 6
    }
}
