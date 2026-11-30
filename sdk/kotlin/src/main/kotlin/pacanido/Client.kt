package pacanido

import java.net.URI
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import kotlinx.serialization.json.*

class ApiError(val status: Int, val code: String, message: String, val field: String?) : RuntimeException(message)

class Client(val base: URI, private var token: String? = null) {
    companion object { const val API_MAJOR = 1 }
    private val http = OkHttpClient.Builder().followRedirects(false).build()
    fun request(method: String, path: String, body: JsonElement? = null): JsonElement {
        require(path.startsWith("/api/"))
        val jsonType = "application/json".toMediaType()
        val payload = when {
            body != null -> body.toString().toRequestBody(jsonType)
            method in setOf("POST", "PUT", "PATCH") -> "".toRequestBody(jsonType)
            else -> null
        }
        val builder = Request.Builder().url(base.resolve(path).toURL()).method(method, payload)
        token?.let { builder.header("Authorization", "Bearer $it") }
        return http.newCall(builder.build()).execute().use { response ->
            val json = response.body?.string()?.takeIf { it.isNotEmpty() }
                ?.let(Json::parseToJsonElement) ?: JsonNull
            if (!response.isSuccessful) {
                val error = json.jsonObject
                throw ApiError(response.code, error.getValue("code").jsonPrimitive.content,
                    error.getValue("message").jsonPrimitive.content, error["field"]?.jsonPrimitive?.contentOrNull)
            }
            json
        }
    }
    fun login(username: String,password: String) {
        val data=request("POST","/api/login",buildJsonObject { put("username",username); put("password",password) })
        token=data.jsonObject.getValue("token").jsonPrimitive.content
    }
}
