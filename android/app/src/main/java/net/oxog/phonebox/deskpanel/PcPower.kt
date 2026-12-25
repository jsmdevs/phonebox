package net.oxog.phonebox.deskpanel

import android.content.Context
import org.json.JSONArray
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import java.util.Locale
import java.util.concurrent.Executors
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * Fork patch, PC power widget: a Smart Life power card in the PC, read and switched by the phone
 * itself, over the home network when the card is in Settings › Devices on your network (see [TuyaLan]), else over the
 * Tuya Cloud API, so the PC can be turned on while its agent is off. The agent hands over the Tuya keys and the card once
 * (GET /api/pcpower/link, see [sync]: the card's local key, or the cloud ones); they are kept in the app's private storage and never reach the panel's page.
 * The page only asks for the state or for on / off, and gets the answer through window.onPcPower(id, json).
 */
class PcPower(private val context: Context, private val link: AgentLink, private val deliver: (String) -> Unit) {
    private val prefs = context.getSharedPreferences("pcpower", Context.MODE_PRIVATE)
    private val worker = Executors.newSingleThreadExecutor()
    private data class Link(val region: String, val id: String, val secret: String, val device: String, val code: String, val localKey: String?)
    @Volatile private var token: String? = null
    @Volatile private var tokenUntil = 0L
    @Volatile private var tokenFor = ""

    private fun saved(): Link? {
        val localKey = prefs.getString("localKey", null)
        val region = prefs.getString("region", null) ?: if (localKey != null) "" else return null
        val id = prefs.getString("id", null) ?: if (localKey != null) "" else return null
        val secret = prefs.getString("secret", null) ?: if (localKey != null) "" else return null
        val sw = prefs.getString("switch", null) ?: return null
        val slash = sw.indexOf('/')
        if (slash <= 0) return null
        return Link(region, id, secret, sw.substring(0, slash), sw.substring(slash + 1), localKey)
    }

    fun ready(): Boolean = saved() != null

    /** Asks the agent for the keys and the card (when it answers) and keeps them; a link it no longer has is forgotten. */
    fun sync() = run {
        try {
            val r = link.request("GET", "/api/pcpower/link", 6000)
            if (r.code != 200) { r.body.close(); return@run }
            val json = JSONObject(r.body.use { it.bufferedReader().readText() })
            val l = json.optJSONObject("link")
            if (l == null) { if (json.has("link")) prefs.edit().clear().apply(); return@run }
            val region = l.optString("region")
            val id = l.optString("accessId")
            val secret = l.optString("accessSecret")
            val sw = l.optString("device")
            val localKey = l.optString("localKey")
            if (localKey.length == 16 && SWITCH.matches(sw)) {
                // the address belongs to one card: another card is looked for again
                val address = if (prefs.getString("switch", null) == sw) prefs.getString("address", null) else null
                prefs.edit().clear().putString("switch", sw).putString("localKey", localKey).putString("address", address).apply()
                return@run
            }
            if (region !in HOSTS || id.isEmpty() || secret.isEmpty() || !SWITCH.matches(sw)) return@run
            prefs.edit().clear().putString("region", region).putString("id", id).putString("secret", secret).putString("switch", sw).apply()
        } catch (_: Exception) {}
    }

    /** "state", "on" or "off"; the answer goes to window.onPcPower([id], json). */
    fun ask(id: Int, action: String) = run {
        val answer = JSONObject().put("id", id)
        try {
            val l = saved() ?: throw TuyaError("not set up")
            if (l.localKey != null) {
                val dp = TuyaLan.dpOf(l.code) ?: throw TuyaError("the card has no local number for ${l.code}")
                val card = TuyaLan(l.device, l.localKey.toByteArray(), { prefs.getString("address", null) }, { prefs.edit().putString("address", it).apply() })
                if (action == "state") answer.put("on", card.read(dp).opt(dp) as? Boolean ?: throw TuyaError("the card reports no ${l.code}")).put("online", true)
                else card.set(dp, action == "on")
                answer.put("ok", true)
            } else when (action) {
                "state" -> {
                    val r = call(l, "GET", "/v1.0/iot-03/devices/${l.device}", "") as? JSONObject ?: throw TuyaError("no answer")
                    answer.put("ok", true).put("online", r.optBoolean("online", false))
                    // the switch value: in the device's details on most projects, else from its status list
                    var on: Boolean? = valueOf(r.optJSONArray("status"), l.code)
                    if (on == null) on = valueOf(call(l, "GET", "/v1.0/iot-03/devices/${l.device}/status", "") as? JSONArray, l.code)
                    if (on == null) throw TuyaError("the card reports no ${l.code}")
                    answer.put("on", on)
                }
                "on", "off" -> {
                    val body = JSONObject().put("commands", JSONArray().put(JSONObject().put("code", l.code).put("value", action == "on"))).toString()
                    val r = call(l, "POST", "/v1.0/iot-03/devices/${l.device}/commands", body)
                    if (r == false) throw TuyaError("Tuya did not accept the command")
                    answer.put("ok", true)
                }
                else -> throw TuyaError("unknown action")
            }
        } catch (e: Exception) {
            answer.put("ok", false).put("error", if (e is TuyaError || e is TuyaLan.Failure) e.message else "${e.javaClass.simpleName}: ${e.message ?: ""}".take(200))
        }
        deliver(answer.toString())
    }

    private fun run(task: () -> Unit) {
        try { worker.execute { try { task() } catch (_: Exception) {} } } catch (_: java.util.concurrent.RejectedExecutionException) {}
    }

    fun close() = worker.shutdownNow()

    private class TuyaError(message: String, val code: Int = 0) : Exception(message)

    private fun valueOf(list: JSONArray?, code: String): Boolean? {
        if (list == null) return null
        for (i in 0 until list.length()) {
            val s = list.optJSONObject(i) ?: continue
            if (s.optString("code") == code) return (s.opt("value") as? Boolean)
        }
        return null
    }

    private fun call(l: Link, method: String, path: String, body: String): Any? {
        for (retry in 0..1) {
            val t = tokenOf(l)
            try { return send(l, t, method, path, body) }
            // another program using the same project can make the kept token invalid
            catch (e: TuyaError) { if (retry == 0 && (e.code == 1010 || e.code == 1011)) token = null else throw e }
        }
        return null
    }

    private fun tokenOf(l: Link): String {
        val key = "${l.region}/${l.id}/${l.secret.hashCode()}"
        token?.let { if (tokenFor == key && System.currentTimeMillis() < tokenUntil) return it }
        val r = send(l, "", "GET", "/v1.0/token?grant_type=1", "") as? JSONObject ?: throw TuyaError("Tuya returned no access token")
        val value = r.optString("access_token").takeIf { it.isNotEmpty() } ?: throw TuyaError("Tuya returned no access token")
        val seconds = r.optInt("expire_time", 0)
        token = value; tokenFor = key
        tokenUntil = System.currentTimeMillis() + (seconds - 60).coerceIn(0, 7200) * 1000L
        return value
    }

    private fun send(l: Link, token: String, method: String, path: String, body: String): Any? {
        val host = HOSTS[l.region] ?: throw TuyaError("unknown Tuya data center")
        val t = System.currentTimeMillis().toString()
        val c = URL(host + path).openConnection() as HttpURLConnection
        try {
            c.requestMethod = method
            c.connectTimeout = 8000
            c.readTimeout = 10000
            c.setRequestProperty("client_id", l.id)
            c.setRequestProperty("sign", sign(l.id, l.secret, token, t, method, path, body))
            c.setRequestProperty("t", t)
            c.setRequestProperty("sign_method", "HMAC-SHA256")
            if (token.isNotEmpty()) c.setRequestProperty("access_token", token)
            if (method != "GET") {
                c.doOutput = true
                c.setRequestProperty("Content-Type", "application/json")
                c.outputStream.use { it.write(body.toByteArray()) }
            }
            val code = c.responseCode
            val text = ((if (code >= 400) c.errorStream else c.inputStream) ?: throw TuyaError("Tuya answered $code")).use { it.bufferedReader().readText() }
            val root = try { JSONObject(text) } catch (_: Exception) { throw TuyaError("Tuya answered $code") }
            if (root.optBoolean("success", false)) return root.opt("result")
            val err = root.optInt("code", 0)
            throw TuyaError(explain(err, root.optString("msg", "answered $code")), err)
        } finally { c.disconnect() }
    }

    companion object {
        val HOSTS = mapOf(
            "us" to "https://openapi.tuyaus.com",
            "us-e" to "https://openapi-ueaz.tuyaus.com",
            "eu" to "https://openapi.tuyaeu.com",
            "eu-w" to "https://openapi-weaz.tuyaeu.com",
            "in" to "https://openapi.tuyain.com",
            "sg" to "https://openapi-sg.iotbing.com",
            "cn" to "https://openapi.tuyacn.com",
        )
        private val SWITCH = Regex("^[A-Za-z0-9_-]{1,64}/[A-Za-z0-9_]{1,64}$")

        private fun hex(bytes: ByteArray) = bytes.joinToString("") { String.format(Locale.ROOT, "%02x", it) }

        /** The same signature as the agent's TuyaCloud.Sign: the URL with its query, before encoding. */
        fun sign(id: String, secret: String, token: String, t: String, method: String, url: String, body: String): String {
            val hash = hex(MessageDigest.getInstance("SHA-256").digest(body.toByteArray()))
            val mac = Mac.getInstance("HmacSHA256")
            mac.init(SecretKeySpec(secret.toByteArray(), "HmacSHA256"))
            return hex(mac.doFinal("$id$token$t$method\n$hash\n\n$url".toByteArray())).uppercase(Locale.ROOT)
        }

        private fun explain(code: Int, msg: String) = (when (code) {
            1004 -> "Tuya rejected the Access Secret"
            1013 -> "Tuya rejected the request time: check the phone's clock"
            1106 -> "Tuya denied access"
            1114 -> "this network's IP address is not in the Tuya project's list"
            28841002, 28841101, 28841105 -> "the Tuya project's IoT Core service is missing or expired"
            else -> "Tuya"
        }) + ": $msg ($code)"
    }
}
