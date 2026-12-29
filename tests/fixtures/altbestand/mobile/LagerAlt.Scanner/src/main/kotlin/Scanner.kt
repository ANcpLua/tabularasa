package lageralt.scanner

fun klassifiziereCode(code: String?): String {
    if (code.isNullOrBlank()) return "leer"
    return when {
        code.startsWith("PAL-") -> "palette"
        code.startsWith("ART-") -> "artikel"
        else -> "unbekannt"
    }
}
