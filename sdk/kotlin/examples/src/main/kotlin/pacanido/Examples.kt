package pacanido

import java.net.URI
import java.net.http.*
import kotlinx.serialization.json.*

private fun env(key:String)=requireNotNull(System.getenv("PACANIDO_"+key))
private fun JsonElement.id()=jsonObject.getValue("id").jsonPrimitive.content

fun main(args:Array<String>) {
    val base=URI(env("BASE_URL"))
    val library=env("LIBRARY")
    if(args.firstOrNull()=="provider") {
        val client=Client(base,env("PROVIDER_KEY"))
        val root="/api/provider/libraries/"+library
        val file=client.request("GET",root+"/files?oshash="+env("OSHASH")).jsonArray.single()
        client.request("POST",root+"/videos",buildJsonObject {
            put("title","SDK sample")
            put("providerProfileId",env("PROFILE"))
            putJsonArray("files") { addJsonObject { put("id",file.id()); put("revision",file.jsonObject.getValue("revision")) } }
        })
    } else {
        val client=Client(base)
        client.login(env("USERNAME"),env("PASSWORD"))
        val root="/api/media/libraries/"+library
        val video=client.request("GET",root+"/videos?search=SDK%20sample").jsonArray.first()
        val file=client.request("GET",root+"/videos/"+video.id()+"/versions").jsonArray.first()
        val play=client.request("POST",root+"/files/"+file.id()+"/play").jsonObject
        val request=HttpRequest.newBuilder(base.resolve(play.getValue("url").jsonPrimitive.content)).header("Range","bytes=0-255").build()
        val response=HttpClient.newHttpClient().send(request,HttpResponse.BodyHandlers.ofByteArray())
        check(response.statusCode()==206 && response.body().size==256)
        client.request("PUT","/api/media/playback/"+play.getValue("sessionId").jsonPrimitive.content+"/progress",
            buildJsonObject { put("positionMs",1000) })
    }
}
