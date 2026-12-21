package autosourcarr.host

/**
 * 0.6.0: extension code reached a class or member of the extension API (or of the Android classes the host supplies)
 * that this host does not have: the JVM's linkage errors, found when the code that needs the part is loaded or run.
 * An extension built for a newer API keeps working as long as the code it runs uses known parts only; when it needs a
 * missing one, the call fails with this message. It says nothing about the site: [SourceBackoff] does not count it
 * and [HostApi] answers it as error type [ERROR_TYPE]. JVM verification is untouched; nothing is skipped or guessed.
 */
class ExtensionApiMismatch(
    val missing: String,
    cause: Throwable,
) : RuntimeException("This extension needs a newer AutoSourcarr: it uses a part of the extension API that this version does not have ($missing). Update AutoSourcarr.", cause) {
    companion object {
        const val ERROR_TYPE = "ExtensionApiMismatch"

        /** The mismatch in [error] or its cause chain (already wrapped, or a linkage error naming the missing part), or null. */
        fun of(error: Throwable): ExtensionApiMismatch? {
            var current: Throwable? = error
            var depth = 0
            while (current != null && depth++ < 16) {
                val here: Throwable = current
                if (here is ExtensionApiMismatch) return here
                val missing = missing(here)
                if (missing != null) return ExtensionApiMismatch(missing.take(300), error)
                current = here.cause.takeIf { it !== here }
            }
            return null
        }

        /** Only the kinds that mean "not present here"; never VirtualMachineError (out of memory, stack overflow) or ThreadDeath. */
        private fun missing(error: Throwable): String? =
            when (error) {
                // "Could not initialize class X" is a static initializer that failed earlier, not a missing class.
                is NoClassDefFoundError -> error.message?.takeUnless { it.startsWith("Could not initialize class") }?.replace('/', '.')
                is ClassNotFoundException -> error.message ?: "a class"
                // Access and instantiation problems are other faults than a missing part.
                is IllegalAccessError, is InstantiationError -> null
                // NoSuchMethodError, NoSuchFieldError and AbstractMethodError are IncompatibleClassChangeErrors.
                is IncompatibleClassChangeError -> error.message ?: error.javaClass.simpleName
                else -> null
            }
    }
}
