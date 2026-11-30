package pacanido.test

import androidx.test.platform.app.InstrumentationRegistry
import java.net.URI
import kotlinx.serialization.json.*
import org.junit.Assert.*
import org.junit.Test
import pacanido.ApiError
import pacanido.Client

class DevicePlaybackTest {
    private fun JsonElement.string(key: String) = jsonObject.getValue(key).jsonPrimitive.content

    @Test fun authorizedDeviceCanPlay() = kotlinx.coroutines.runBlocking {
        val args = InstrumentationRegistry.getArguments()
        val base = URI(args.getString("baseUrl")!!)
        val client = Client(base, args.getString("deviceToken")!!)
        val library = client.requestSuspending("GET", "/api/media/libraries").jsonArray.single().string("id")
        assertEquals(args.getString("library"), library)
        val root = "/api/media/libraries/$library"
        val video = client.requestSuspending("GET", "$root/videos").jsonArray.single().string("id")
        val file = client.requestSuspending("GET", "$root/videos/$video/versions").jsonArray.first().string("id")
        val playback = client.requestSuspending("POST", "$root/files/$file/play")
        assertTrue(playback.string("url").isNotBlank())
        val stream = base.resolve(playback.string("url")).toURL().openConnection()
        stream.setRequestProperty("Range", "bytes=0-15")
        stream.getInputStream().use { assertEquals(16, it.readBytes().size) }

        try {
            Client(base).requestSuspending("GET", "/api/media/libraries")
            fail("Expected authentication error")
        } catch (error: ApiError) {
            assertEquals(401, error.status)
            assertEquals("authentication_required", error.code)
        }
    }
}
