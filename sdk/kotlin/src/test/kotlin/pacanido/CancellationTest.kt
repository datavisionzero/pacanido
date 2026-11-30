package pacanido

import java.net.ServerSocket
import java.net.URI
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking

class CancellationTest {
    @Test fun cancellationClosesConnectionBeforeResponseCompletes() = runBlocking {
        ServerSocket(0, 1, java.net.InetAddress.getByName("127.0.0.1")).use { server ->
            server.soTimeout = 5000
            val client = Client(URI("http://127.0.0.1:${server.localPort}"))
            val request = launch(start = CoroutineStart.UNDISPATCHED) {
                client.requestSuspending("GET", "/api/test")
            }
            server.accept().use { socket ->
                socket.soTimeout = 5000
                val reader = socket.getInputStream().bufferedReader()
                while (!reader.readLine().isNullOrEmpty()) { /* consume request headers */ }
                socket.getOutputStream().write("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n{".toByteArray())
                request.cancelAndJoin()
                assertEquals(-1, reader.read(), "Client should close the unfinished HTTP exchange")
            }
        }
    }
}
