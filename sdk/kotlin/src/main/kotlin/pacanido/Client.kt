package pacanido

import java.io.IOException
import java.net.URI
import java.net.URLEncoder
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
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.*

class ApiError(val status: Int, val code: String, message: String, val field: String?) : RuntimeException(message)

@Serializable
enum class MatchConfidence {
    @SerialName("exact") EXACT,
    @SerialName("probable") PROBABLE
}

@Serializable
data class Library(val id: String, val name: String, val profileId: String, val hasShare: Boolean)

@Serializable
data class Video(val id: String, val title: String, val generated: Boolean, val matchConfidence: MatchConfidence?)

@Serializable
data class VideoVersion(
    val id: String, val versionLabel: String?, val positionMs: Long, val directory: String,
    val generated: Boolean, val matchConfidence: MatchConfidence?
)

@Serializable
data class MediaDirectory(
    val name: String, val path: String, val videoCount: Int, val directVideoCount: Int, val hasSubdirectories: Boolean
)

@Serializable
data class DirectoryPage(val path: String, val items: List<MediaDirectory>)

class Client(val base: URI, @Volatile private var token: String? = null) : AutoCloseable {
    companion object { const val API_MAJOR = 3 }
    private val http = OkHttpClient.Builder().followRedirects(false).build()
    /** Release the connection pool and dispatcher after all calls have finished. */
    override fun close() {
        http.connectionPool.evictAll()
        http.dispatcher.executorService.shutdown()
    }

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

    private val reader = Json { ignoreUnknownKeys = true }

    private fun escape(value: String) = URLEncoder.encode(value, "UTF-8").replace("+", "%20")
    private fun media(library: String) = "/api/media/libraries/" + escape(library)
    private suspend inline fun <reified T> read(path: String): T =
        reader.decodeFromJsonElement(requestSuspending("GET", path))

    suspend fun libraries(): List<Library> = read("/api/media/libraries")

    suspend fun directories(library: String, parent: String = ""): DirectoryPage =
        read(media(library) + "/directories?parent=" + escape(parent))

    suspend fun videos(
        library: String, search: String? = null, directory: String? = null,
        includeSubdirectories: Boolean = false, offset: Int = 0, limit: Int = 100
    ): List<Video> {
        val path = buildString {
            append(media(library) + "/videos?offset=$offset&limit=$limit")
            if (search != null) append("&search=" + escape(search))
            if (directory != null) append("&directory=" + escape(directory))
            if (includeSubdirectories) append("&includeSubdirectories=true")
        }
        return read(path)
    }

    suspend fun video(library: String, id: String): Video = read(media(library) + "/videos/" + escape(id))

    suspend fun versions(library: String, video: String): List<VideoVersion> =
        read(media(library) + "/videos/" + escape(video) + "/versions")

    suspend fun providerVideo(library: String, id: String): Video =
        read("/api/provider/libraries/" + escape(library) + "/videos/" + escape(id))
}
