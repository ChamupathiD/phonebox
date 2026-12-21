package net.oxog.phonebox.deskpanel

import android.view.WindowManager
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class LanDiscoveryAndBlackoutTest {

    @Test
    fun extractsValidHexFingerprintPrefixesAndRejectsMalformedValues() {
        val valid = mapOf("fp" to "0123456789ABCDEF".toByteArray())
        assertEquals("0123456789abcdef", LanDiscoveryMatch.extractFingerprintPrefix(valid))
        assertNull(LanDiscoveryMatch.extractFingerprintPrefix(mapOf("fp" to "short".toByteArray())))
        assertNull(LanDiscoveryMatch.extractFingerprintPrefix(mapOf("fp" to "zzzzzzzzzzzz".toByteArray())))
        assertNull(LanDiscoveryMatch.extractFingerprintPrefix(emptyMap()))
        assertNull(LanDiscoveryMatch.extractFingerprintPrefix(null))
    }

    @Test
    fun matchesPairedPcByFingerprintPrefix() {
        val fullFp = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
        assertTrue(LanDiscoveryMatch.matchesPairedPc(fullFp, "0123456789abcdef"))
        assertTrue(LanDiscoveryMatch.matchesPairedPc(fullFp, "0123456789ABCDEF"))
        assertTrue(LanDiscoveryMatch.matchesPairedPc(fullFp, null))
        assertFalse(LanDiscoveryMatch.matchesPairedPc(fullFp, "fedcba9876543210"))
    }

    @Test
    fun acceptsOnlyPrivateLanAndTailscaleIpv4Addresses() {
        assertTrue(LanDiscoveryMatch.isPrivateIpv4("192.168.1.42"))
        assertTrue(LanDiscoveryMatch.isPrivateIpv4("10.0.0.15"))
        assertTrue(LanDiscoveryMatch.isPrivateIpv4("172.16.0.1"))
        assertTrue(LanDiscoveryMatch.isPrivateIpv4("172.31.255.254"))
        assertTrue(LanDiscoveryMatch.isPrivateIpv4("100.64.0.1"))
        assertTrue(LanDiscoveryMatch.isPrivateIpv4("100.127.255.254"))

        assertFalse(LanDiscoveryMatch.isPrivateIpv4("8.8.8.8"))
        assertFalse(LanDiscoveryMatch.isPrivateIpv4("172.15.0.1"))
        assertFalse(LanDiscoveryMatch.isPrivateIpv4("172.32.0.1"))
        assertFalse(LanDiscoveryMatch.isPrivateIpv4("127.0.0.1"))
        assertFalse(LanDiscoveryMatch.isPrivateIpv4("::1"))
        assertFalse(LanDiscoveryMatch.isPrivateIpv4("not-an-ip"))
        assertFalse(LanDiscoveryMatch.isPrivateIpv4(null))
    }

    @Test
    fun exitAppClearsKeepScreenOnAndFinishesActivity() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup()
        try {
            val activity = controller.get()
            assertTrue(activity.window.attributes.flags and WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON != 0)
            val keyField = MainActivity::class.java.getDeclaredField("bridgeKey").apply { isAccessible = true }
            val bridgeKey = keyField.get(activity) as String
            val bridge = activity.Bridge()

            // Wrong key is ignored
            bridge.exitApp("wrong-key")
            assertFalse(activity.isFinishing)

            // Valid key clears keep-screen-on and finishes the task
            bridge.exitApp(bridgeKey)
            assertEquals(0, activity.window.attributes.flags and WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            assertTrue(activity.isFinishing)
        } finally {
            controller.pause().stop().destroy()
        }
    }
}
