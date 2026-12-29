package lageralt.scanner

import org.junit.jupiter.api.Test

class ScannerTest {
    @Test
    fun erkenntPalette() {
        check(klassifiziereCode("PAL-10") == "palette")
    }
}
