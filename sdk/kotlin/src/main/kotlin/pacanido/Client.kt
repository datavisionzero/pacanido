package pacanido

import java.io.IOException
import java.net.URI
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException
import kotlinx.coroutines.suspendCancellableCoroutine
import okhttp3.Call
import okhttp3.Callback
import okhttp3.Response
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import kotlinx.serialization.json.*

class ApiError(val status: Int, val code: String, message: String, val field: String?) : RuntimeException(message)

class Client(val base: URI, @Volatile private var token: String? = null) {
    companion object { const val API_MAJOR = 1 }
    private val http = OkHttpClient.Builder().followRedirects(false).build()
    fun request(method: String, path: String, body: JsonElement? = null): JsonElement =
        newCall(method, path, body).execute().decode()

    suspend fun requestSuspending(method: String, path: String, body: JsonElement? = null): JsonElement {
        val call = newCall(method, path, body)
        return suspendCancellableCoroutine { continuation ->
            continuation.invokeOnCancellation { call.cancel() }
            call.enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    continuation.resumeWithException(e)
                }

                override fun onResponse(call: Call, response: Response) {
                    val result = try {
                        response.decode()
                    } catch (e: Exception) {
                        continuation.resumeWithException(e)
                        return
                    }
                    continuation.resume(result)
                }
            })
        }
    }

    private fun newCall(method: String, path: String, body: JsonElement?): Call {
        require(path.startsWith("/api/"))
        val jsonType = "application/json".toMediaType()
        val payload = when {
            body != null -> body.toString().toRequestBody(jsonType)
            method in setOf("POST", "PUT", "PATCH") -> "".toRequestBody(jsonType)
            else -> null
        }
        val builder = Request.Builder().url(base.resolve(path).toURL()).method(method, payload)
        token?.let { builder.header("Authorization", "Bearer $it") }
        return http.newCall(builder.build())
    }

    private fun Response.decode(): JsonElement = use { response ->
        val text = response.body?.string()?.takeIf { it.isNotEmpty() }
        if (!response.isSuccessful) {
            // Proxies and unmatched routes answer with empty or HTML bodies.
            val error = text?.let { runCatching { Json.parseToJsonElement(it).jsonObject }.getOrNull() }
            // Only string members count; objects, arrays, numbers and null fall back to the defaults.
            fun member(key: String) = (error?.get(key) as? JsonPrimitive)?.takeIf { it.isString }?.content
            throw ApiError(response.code, member("code") ?: "http_error",
                member("message") ?: "Request failed (${response.code}).",
                member("field"))
        }
        text?.let(Json::parseToJsonElement) ?: JsonNull
    }

    private fun credentials(username: String, password: String) = buildJsonObject {
        put("username", username)
        put("password", password)
    }

    private fun storeToken(data: JsonElement) {
        token = data.jsonObject.getValue("token").jsonPrimitive.content
    }

    fun login(username: String, password: String) {
        storeToken(request("POST", "/api/login", credentials(username, password)))
    }

    suspend fun loginSuspending(username: String, password: String) {
        storeToken(requestSuspending("POST", "/api/login", credentials(username, password)))
    }
}
