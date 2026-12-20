package pacanido.test

import androidx.test.platform.app.InstrumentationRegistry
import java.net.URI
import kotlinx.serialization.json.*
import org.junit.Assert.*
import org.junit.Test
import pacanido.ApiError
import pacanido.Client
import pacanido.MatchConfidence

class DevicePlaybackTest {
    private fun JsonElement.string(key: String) = jsonObject.getValue(key).jsonPrimitive.content

    @Test fun authorizedDeviceCanPlay() = kotlinx.coroutines.runBlocking {
        val args = InstrumentationRegistry.getArguments()
        val base = URI(args.getString("baseUrl")!!)
        val client = Client(base, args.getString("deviceToken")!!)
        val library = client.libraries().single().id
        assertEquals(args.getString("library"), library)
        val root = "/api/media/libraries/$library"
        val folder = client.directories(library)
        val video = client.videos(library, directory = folder.path).single()
        assertFalse(video.generated)
        assertEquals(MatchConfidence.EXACT, video.matchConfidence)
        val file = client.versions(library, video.id).first().id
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
