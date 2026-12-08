package net.oxog.phonebox.deskpanel

import org.junit.Assert.assertEquals
import org.junit.Test

/** Fork patch: the phone signs Tuya requests like the agent (the same vectors as the agent's TuyaCloudTests). */
class PcPowerTest {
    @Test
    fun requestsAreSignedAsTuyaExpects() {
        assertEquals("3A0955D30829FF424CDE7A508D72DCD4D6C25196F5C0F566866AA52FEB633802",
            PcPower.sign("id", "secret", "", "1700000000000", "GET", "/v1.0/token?grant_type=1", ""))
        assertEquals("CB7B135CC2DFE1577515227AD0A9ED8F1DF312C588F8CAE64C142C6B458EECA3",
            PcPower.sign("id", "secret", "tok", "1700000000000", "POST", "/v1.0/iot-03/devices/dev1/commands",
                "{\"commands\":[{\"code\":\"switch_1\",\"value\":true}]}"))
    }
}
