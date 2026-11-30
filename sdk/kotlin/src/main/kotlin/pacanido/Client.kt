package pacanido

import java.net.URI
import java.net.http.HttpClient
import java.net.http.HttpRequest
import java.net.http.HttpResponse
import kotlinx.serialization.json.*

class ApiError(val status: Int, val code: String, message: String, val field: String?) : RuntimeException(message)

class Client(val base: URI, private var token: String? = null) {
    companion object { const val API_MAJOR = 1 }
    private val http = HttpClient.newHttpClient()
    fun request(method: String, path: String, body: JsonElement? = null): JsonElement {
        require(path.startsWith("/api/"))
        val builder = HttpRequest.newBuilder(base.resolve(path)).header("Content-Type", "application/json")
        token?.let { builder.header("Authorization", "Bearer "+it) }
        val request = builder.method(method, body?.let { HttpRequest.BodyPublishers.ofString(it.toString()) }
            ?: HttpRequest.BodyPublishers.noBody()).build()
        val response = http.send(request, HttpResponse.BodyHandlers.ofString())
        val json = response.body().takeIf { it.isNotEmpty() }?.let(Json::parseToJsonElement) ?: JsonNull
        if (response.statusCode() !in 200..299) {
            val error = json.jsonObject
            throw ApiError(response.statusCode(),error.getValue("code").jsonPrimitive.content,
                error.getValue("message").jsonPrimitive.content,error["field"]?.jsonPrimitive?.contentOrNull)
        }
        return json
    }
    fun login(username: String,password: String) {
        val data=request("POST","/api/login",buildJsonObject { put("username",username); put("password",password) })
        token=data.jsonObject.getValue("token").jsonPrimitive.content
    }
}
