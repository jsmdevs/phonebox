package net.oxog.phonebox.deskpanel

import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.Socket
import java.net.SocketTimeoutException
import java.nio.ByteBuffer
import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * Fork patch: a Smart Life / Tuya device on the same network, without Tuya's cloud (local protocol 3.5: AES-GCM frames
 * over TCP 6668, with a session key agreed from the device's local key). The router may move the device to another
 * address, so it is looked for by its id (UDP 7000) whenever the last known address does not work.
 *
 * [address] / [remember]: the last address that worked, kept by the caller.
 */
class TuyaLan(private val device: String, private val key: ByteArray, private val address: () -> String?, private val remember: (String) -> Unit,
    private val port: Int = PORT, private val find: (String) -> Found? = ::discover) {
    class Failure(message: String) : Exception(message)
    data class Found(val ip: String, val version: String)

    /** The device's values by number ("dps"), at least [dp] among them. */
    fun read(dp: String): JSONObject = connect().use { s ->
        s.send(DP_QUERY_NEW, "{}".toByteArray())
        val end = System.currentTimeMillis() + REPLY_MS
        while (System.currentTimeMillis() < end) {
            val dps = dpsOf(s.receive().payload)
            if (dps != null && dps.has(dp)) return dps
        }
        throw Failure("the device did not report value $dp")
    }

    /** Sets an on / off value. Sent once: only finding the device and agreeing on the key are tried again. */
    fun set(dp: String, on: Boolean) = connect().use { s ->
        val data = JSONObject().put("protocol", 5).put("t", System.currentTimeMillis() / 1000)
            .put("data", JSONObject().put("dps", JSONObject().put(dp, on))).toString()
        s.send(CONTROL_NEW, VERSION_HEADER + data.toByteArray())
        val end = System.currentTimeMillis() + REPLY_MS
        while (System.currentTimeMillis() < end) {
            val f = s.receive()
            // the answer to the command, or the device already reporting the new value
            if (f.cmd == CONTROL_NEW) {
                if (f.payload.size >= 4 && ByteBuffer.wrap(f.payload).int != 0) throw Failure("the device refused the command")
                return@use
            }
            if (dpsOf(f.payload)?.opt(dp) == on) return@use
        }
        throw Failure("the device did not confirm the command")
    }

    private fun connect(): Session {
        address()?.let { ip -> try { return Session(ip) } catch (_: IOException) {} catch (_: Failure) {} catch (_: java.security.GeneralSecurityException) {} }
        val f = find(device) ?: throw Failure("the device was not found on this network")
        if (f.version != "3.5") throw Failure("the device speaks local protocol ${f.version}; only 3.5 is supported")
        val s = try { Session(f.ip) }
            catch (e: IOException) { throw Failure("the device at ${f.ip} does not answer (${e.message})") }
            catch (_: java.security.GeneralSecurityException) { throw Failure("the device did not accept the local key") }
        remember(f.ip)
        return s
    }

    private inner class Session(ip: String) : java.io.Closeable {
        private val socket = Socket()
        private var secret = key
        private var seq = 0

        init {
            try {
                socket.connect(InetSocketAddress(ip, port), CONNECT_MS)
                socket.soTimeout = REPLY_MS
                val mine = ByteArray(16).also { RANDOM.nextBytes(it) }
                send(SESSION_START, mine)
                var f = receive()
                while (f.cmd != SESSION_ANSWER) f = receive()
                val theirs = nonceOf(f.payload, key, mine) ?: throw Failure("the device did not accept the local key")
                send(SESSION_FINISH, hmac(key, theirs))
                secret = sessionKey(key, mine, theirs)
            } catch (e: Exception) { close(); throw e }
        }

        fun send(cmd: Int, payload: ByteArray) {
            socket.getOutputStream().run { write(pack(++seq, cmd, payload, secret, ByteArray(12).also { RANDOM.nextBytes(it) })); flush() }
        }
        fun receive(): Frame = readFrame(DataInputStream(socket.getInputStream()), secret)
        override fun close() { try { socket.close() } catch (_: IOException) {} }
    }

    internal class Frame(val cmd: Int, val payload: ByteArray)

    companion object {
        const val PORT = 6668
        private const val DISCOVERY_PORT = 7000
        private const val CONNECT_MS = 2500
        private const val REPLY_MS = 4000
        private const val DISCOVERY_MS = 5000
        internal const val SESSION_START = 3
        internal const val SESSION_ANSWER = 4
        internal const val SESSION_FINISH = 5
        internal const val CONTROL_NEW = 0x0d
        internal const val DP_QUERY_NEW = 0x10
        private const val DISCOVER = 0x25
        private const val PREFIX = 0x00006699
        private const val SUFFIX = 0x00009966
        private const val MAX_FRAME = 64 * 1024
        private val RANDOM = SecureRandom()
        internal val VERSION_HEADER = "3.5".toByteArray() + ByteArray(12)
        /** The fixed key every Tuya app and device uses for the discovery messages (not a secret). */
        internal val UDP_KEY: ByteArray = MessageDigest.getInstance("MD5").digest("yGAdlopoPVldABfn".toByteArray())

        /** The value number of a cloud switch code (switch_2 is 2, switch is 1); null for codes without a fixed number. */
        fun dpOf(code: String): String? = if (code == "switch") "1" else Regex("^switch_([1-6])$").find(code)?.groupValues?.get(1)

        internal fun hmac(key: ByteArray, data: ByteArray): ByteArray =
            Mac.getInstance("HmacSHA256").run { init(SecretKeySpec(key, "HmacSHA256")); doFinal(data) }

        private fun gcm(mode: Int, key: ByteArray, iv: ByteArray) =
            Cipher.getInstance("AES/GCM/NoPadding").apply { init(mode, SecretKeySpec(key, "AES"), GCMParameterSpec(128, iv)) }

        /** prefix, 2 zero bytes, sequence, command, length (all but the length itself signed too), iv, data, tag, suffix. */
        internal fun pack(seq: Int, cmd: Int, payload: ByteArray, key: ByteArray, iv: ByteArray): ByteArray {
            val head = ByteBuffer.allocate(14).putShort(0).putInt(seq).putInt(cmd).putInt(12 + payload.size + 16).array()
            val sealed = gcm(Cipher.ENCRYPT_MODE, key, iv).run { updateAAD(head); doFinal(payload) }
            return ByteArrayOutputStream().apply {
                write(ByteBuffer.allocate(4).putInt(PREFIX).array()); write(head); write(iv); write(sealed)
                write(ByteBuffer.allocate(4).putInt(SUFFIX).array())
            }.toByteArray()
        }

        internal fun readFrame(input: DataInputStream, key: ByteArray): Frame {
            if (input.readInt() != PREFIX) throw IOException("not a Tuya 3.5 message")
            val head = ByteArray(14).also { input.readFully(it) }
            val h = ByteBuffer.wrap(head)
            val cmd = h.getInt(6)
            val length = h.getInt(10)
            if (length < 28 || length > MAX_FRAME) throw IOException("bad Tuya message length")
            val body = ByteArray(length).also { input.readFully(it) }
            if (input.readInt() != SUFFIX) throw IOException("bad Tuya message end")
            val plain = gcm(Cipher.DECRYPT_MODE, key, body.copyOf(12)).run { updateAAD(head); doFinal(body, 12, length - 12) }
            return Frame(cmd, plain)
        }

        /** The device's nonce, when its answer proves it knows the key (some put a 4-byte result code in front). */
        internal fun nonceOf(payload: ByteArray, key: ByteArray, mine: ByteArray): ByteArray? {
            if (payload.size < 48) return null
            val p = payload.copyOfRange(payload.size - 48, payload.size)
            return if (MessageDigest.isEqual(p.copyOfRange(16, 48), hmac(key, mine))) p.copyOf(16) else null
        }

        internal fun sessionKey(key: ByteArray, mine: ByteArray, theirs: ByteArray): ByteArray {
            val mixed = ByteArray(16) { (mine[it].toInt() xor theirs[it].toInt()).toByte() }
            return gcm(Cipher.ENCRYPT_MODE, key, mine.copyOf(12)).doFinal(mixed).copyOf(16)
        }

        /** The values in an answer ({"dps":..}) or a report ({"data":{"dps":..}}), after any binary header. */
        internal fun dpsOf(payload: ByteArray): JSONObject? {
            val start = payload.indexOf('{'.code.toByte())
            if (start < 0) return null
            val o = try { JSONObject(String(payload, start, payload.size - start, Charsets.UTF_8)) } catch (_: org.json.JSONException) { return null }
            return o.optJSONObject("dps") ?: o.optJSONObject("data")?.optJSONObject("dps")
        }

        /** Asks every local network for its 3.5 devices and waits for the one with this id. */
        fun discover(device: String): Found? {
            val socket = DatagramSocket(null)
            try {
                socket.reuseAddress = true
                socket.broadcast = true
                socket.bind(InetSocketAddress(DISCOVERY_PORT))
                val end = System.currentTimeMillis() + DISCOVERY_MS
                var asked = 0L
                val buffer = ByteArray(4096)
                while (System.currentTimeMillis() < end) {
                    if (System.currentTimeMillis() - asked > 1500) { asked = System.currentTimeMillis(); ask(socket) }
                    socket.soTimeout = 500
                    val packet = DatagramPacket(buffer, buffer.size)
                    try { socket.receive(packet) } catch (_: SocketTimeoutException) { continue }
                    // not from a Tuya device, or this phone's own question
                    val o = try {
                        val plain = readFrame(DataInputStream(packet.data.inputStream(0, packet.length)), UDP_KEY).payload
                        val start = plain.indexOf('{'.code.toByte())
                        if (start < 0) continue
                        JSONObject(String(plain, start, plain.size - start, Charsets.UTF_8))
                    } catch (_: Exception) { continue }
                    if (o.optString("gwId") == device) return Found(packet.address.hostAddress ?: continue, o.optString("version"))
                }
                return null
            } catch (e: IOException) { throw Failure("could not search this network: ${e.message}") }
            finally { socket.close() }
        }

        private fun ask(socket: DatagramSocket) {
            for (nic in NetworkInterface.getNetworkInterfaces()) {
                if (!nic.isUp || nic.isLoopback) continue
                for (a in nic.interfaceAddresses) {
                    val to: InetAddress = a.broadcast ?: continue
                    if (a.address !is Inet4Address) continue
                    val body = JSONObject().put("from", "app").put("ip", a.address.hostAddress).toString().toByteArray()
                    val message = pack(0, DISCOVER, body, UDP_KEY, ByteArray(12).also { RANDOM.nextBytes(it) })
                    try { socket.send(DatagramPacket(message, message.size, to, DISCOVERY_PORT)) } catch (_: IOException) {}
                }
            }
        }
    }
}
