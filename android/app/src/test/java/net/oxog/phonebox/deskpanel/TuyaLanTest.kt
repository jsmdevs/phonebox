package net.oxog.phonebox.deskpanel

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Test
import java.io.DataInputStream
import java.net.InetAddress
import java.net.ServerSocket
import kotlin.concurrent.thread

/** Fork patch: Tuya's local protocol 3.5, against messages made with tinytuya and a fake device (invented keys). */
class TuyaLanTest {
    private val key = "0123456789abcdef".toByteArray()
    private val mine = ByteArray(16) { it.toByte() }
    private val theirs = ByteArray(16) { (100 + it).toByte() }
    private val iv = "abcdefghijkl".toByteArray()
    private fun hex(b: ByteArray) = b.joinToString("") { "%02x".format(it) }
    private fun bytes(s: String) = s.chunked(2).map { it.toInt(16).toByte() }.toByteArray()
    private fun frame(s: String, k: ByteArray) = TuyaLan.readFrame(DataInputStream(bytes(s).inputStream()), k)

    @Test
    fun messagesMatchTinytuya() {
        assertEquals("00006699000000000001000000030000002c6162636465666768696a6b6ce5d37eb657a05fa25139be31fa33d10697dcd45bace59af4579295704b178bfe00009966",
            hex(TuyaLan.pack(1, TuyaLan.SESSION_START, mine, key, iv)))
        val answer = frame("0000669900000000000700000004000000506162636465666768696a6b6ce5d27cb537c03fc23159de519a53b1667a649e9488836f7a1ac873eaa8c87cbcb6199f71bd2f4af03708b98beecfd338a57ee96dc806ea76be10cc41f889afbdb1cb671600009966", key)
        assertEquals(TuyaLan.SESSION_ANSWER, answer.cmd)
        assertArrayEquals(theirs, TuyaLan.nonceOf(answer.payload, key, mine))
        assertNull(TuyaLan.nonceOf(answer.payload, "another key 1234".toByteArray(), mine))
        assertEquals("00006699000000000002000000050000003c6162636465666768696a6b6c70d9b408aa356fa82144ec966ba72fff08760b9ac52f91ebf17f1b71a781afa39cda630d0e3711592fcaddb104aadde900009966",
            hex(TuyaLan.pack(2, TuyaLan.SESSION_FINISH, TuyaLan.hmac(key, theirs), key, iv)))
        val session = TuyaLan.sessionKey(key, mine, theirs)
        assertEquals("995ba0797218575a8c42637ebce7cc51", hex(session))
        assertEquals("00006699000000000003000000100000001e6162636465666768696a6b6c175aaaf38bf07683a27ef81b843bcb506b5700009966",
            hex(TuyaLan.pack(3, TuyaLan.DP_QUERY_NEW, "{}".toByteArray(), session, iv)))
        val dps = TuyaLan.dpsOf(frame("00006699000000000008000000100000003c6162636465666768696a6b6c6c270129c9aedd607538798265cea800cada98add0a7f5214b2766e094c4f2972e584b11b32573f66adb4fc5c4a06ca400009966", session).payload)!!
        assertEquals(true, dps.get("1"))
        assertEquals("6c1ec8e2bb9bb59ab50b0daf649b410a", hex(TuyaLan.UDP_KEY))
    }

    @Test
    fun switchCodesHaveTheirNumbers() {
        assertEquals("1", TuyaLan.dpOf("switch"))
        assertEquals("2", TuyaLan.dpOf("switch_2"))
        assertNull(TuyaLan.dpOf("switch_usb1"))
    }

    /** A device that answers one connection after another; [on] is its switch. */
    private inner class FakeDevice(@Volatile var on: Boolean, val refuse: Boolean = false) : AutoCloseable {
        val server = ServerSocket(0, 5, InetAddress.getLoopbackAddress())
        val commands = java.util.Collections.synchronizedList(mutableListOf<String>())
        private val worker = thread(isDaemon = true) {
            while (true) {
                val s = try { server.accept() } catch (_: java.io.IOException) { return@thread }
                try { s.use { serve(DataInputStream(it.getInputStream()), it.getOutputStream()) } } catch (_: Exception) {}
            }
        }
        private fun serve(input: DataInputStream, out: java.io.OutputStream) {
            val start = TuyaLan.readFrame(input, key)
            out.write(TuyaLan.pack(1, TuyaLan.SESSION_ANSWER, ByteArray(4) + theirs + TuyaLan.hmac(key, start.payload), key, iv))
            check(TuyaLan.readFrame(input, key).payload.contentEquals(TuyaLan.hmac(key, theirs)))
            val session = TuyaLan.sessionKey(key, start.payload, theirs)
            val f = TuyaLan.readFrame(input, session)
            if (f.cmd == TuyaLan.CONTROL_NEW) {
                val text = String(f.payload, 15, f.payload.size - 15)
                commands += String(f.payload, 0, 3) + " " + org.json.JSONObject(text).getJSONObject("data")
                if (!refuse) on = TuyaLan.dpsOf(f.payload)!!.getBoolean("1")
                out.write(TuyaLan.pack(2, f.cmd, byteArrayOf(0, 0, 0, if (refuse) 1 else 0), session, iv))
            } else out.write(TuyaLan.pack(2, f.cmd, ByteArray(4) + "{\"dps\":{\"1\":$on,\"101\":\"0\"}}".toByteArray(), session, iv))
        }
        override fun close() { server.close(); worker.join(2000) }
    }
    private fun client(d: FakeDevice, k: ByteArray = key, known: String? = "127.0.0.1", remember: (String) -> Unit = {}, version: String = "3.5") =
        TuyaLan("dev1", k, { known }, remember, d.server.localPort) { TuyaLan.Found("127.0.0.1", version) }

    @Test
    fun readsAndSwitches() = FakeDevice(on = true).use { d ->
        assertEquals(true, client(d).read("1").get("1"))
        assertEquals(emptyList<String>(), d.commands) // reading never sends a command
        client(d).set("1", false)
        assertEquals(listOf("3.5 {\"dps\":{\"1\":false}}"), d.commands)
        assertEquals(false, client(d).read("1").get("1"))
    }

    @Test
    fun anotherAddressIsFoundAndRemembered() = FakeDevice(on = false).use { d ->
        var kept = ""
        assertEquals(false, client(d, known = null, remember = { kept = it }).read("1").get("1"))
        assertEquals("127.0.0.1", kept)
    }

    @Test
    fun failuresSayWhy() {
        FakeDevice(on = true, refuse = true).use { d ->
            assertEquals("the device refused the command", assertThrows(TuyaLan.Failure::class.java) { client(d).set("1", false) }.message)
            assertEquals(1, d.commands.size) // sent once, not repeated
            assertEquals("the device speaks local protocol 3.3; only 3.5 is supported",
                assertThrows(TuyaLan.Failure::class.java) { client(d, known = null, version = "3.3").read("1") }.message)
            assertThrows(TuyaLan.Failure::class.java) { client(d, "another key 1234".toByteArray()).read("1") }
        }
    }
}
