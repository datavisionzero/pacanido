package pacanido

import java.net.URI
import java.net.http.*
import kotlinx.serialization.json.*

private fun env(key:String)=requireNotNull(System.getenv("PACANIDO_"+key))

suspend fun main(args:Array<String>) {
    val base=URI(env("BASE_URL"))
    val library=env("LIBRARY")
    val provider = args.firstOrNull() == "provider"
    val client = Client(base, if (provider) env("PROVIDER_KEY") else null)
    try {
        if (provider) {
            val root="/api/provider/libraries/"+library
            val file=client.requestSuspending("GET",root+"/files?oshash="+env("OSHASH")).jsonArray.single()
            val id = requireNotNull(file.jsonObject.getValue("videoId").jsonPrimitive.contentOrNull)
            val video = client.providerVideo(library, id)
            check(!video.generated && video.matchConfidence == MatchConfidence.EXACT)
        } else {
            client.loginSuspending(env("USERNAME"),env("PASSWORD"))
            val root="/api/media/libraries/"+library
            check(!client.libraries().single { it.id == library }.hasShare)
            val page = client.directories(library)
            val video = client.videos(library, search = "Signal study", directory = page.path, includeSubdirectories = true).single()
            check(client.video(library, video.id) == video && !video.generated && video.matchConfidence == MatchConfidence.EXACT)
            val file = client.versions(library, video.id).first()
            check(file.directory == page.path && !file.generated && file.matchConfidence == MatchConfidence.EXACT)
            val play = client.requestSuspending("POST", root + "/files/" + file.id + "/play").jsonObject
            val request=HttpRequest.newBuilder(base.resolve(play.getValue("url").jsonPrimitive.content)).header("Range","bytes=0-255").build()
            val response=HttpClient.newHttpClient().send(request,HttpResponse.BodyHandlers.ofByteArray())
            check(response.statusCode()==206 && response.body().size==256)
            client.requestSuspending("PUT","/api/media/playback/"+play.getValue("sessionId").jsonPrimitive.content+"/progress",
                buildJsonObject { put("positionMs",1000) })
        }
    } finally {
        client.close()
    }
}
