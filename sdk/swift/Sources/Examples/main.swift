import Pacanido
import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

struct Record: Decodable { let id:String; let revision:Int? }
struct Playback: Decodable { let url:String; let sessionId:String }
struct Input: Encodable {
    struct File: Encodable { let id:String; let revision:Int }
    let providerProfileId:String
    let title="SDK sample"
    let files:[File]
}
func env(_ key:String) throws -> String {
    guard let value=ProcessInfo.processInfo.environment["PACANIDO_"+key] else {throw URLError(.userAuthenticationRequired)}
    return value
}
let base=URL(string:try env("BASE_URL"))!
let library=try env("LIBRARY")
let decoder=JSONDecoder()
if CommandLine.arguments.last=="provider" {
    let client=Client(base:base,token:try env("PROVIDER_KEY"))
    let root="/api/provider/libraries/"+library
    let data=try await client.request("GET",root+"/files?oshash="+env("OSHASH"))
    let files=try decoder.decode([Record].self,from:data)
    guard files.count==1,let file=files.first,let revision=file.revision else {throw URLError(.resourceUnavailable)}
    let input=Input(providerProfileId:try env("PROFILE"),files:[.init(id:file.id,revision:revision)])
    _=try await client.request("POST",root+"/videos",body:JSONEncoder().encode(input))
} else {
    let client=Client(base:base)
    try await client.login(username:env("USERNAME"),password:env("PASSWORD"))
    let root="/api/media/libraries/"+library
    let list=try await client.request("GET",root+"/videos?search=SDK%20sample")
    guard let video=try decoder.decode([Record].self,from:list).first else {throw URLError(.resourceUnavailable)}
    let versions=try await client.request("GET",root+"/videos/"+video.id+"/versions")
    guard let file=try decoder.decode([Record].self,from:versions).first else {throw URLError(.resourceUnavailable)}
    let session=try await client.request("POST",root+"/files/"+file.id+"/play")
    let play=try decoder.decode(Playback.self,from:session)
    var request=URLRequest(url:URL(string:play.url,relativeTo:base)!)
    request.setValue("bytes=0-255",forHTTPHeaderField:"Range")
    let (data,response)=try await URLSession.shared.data(for:request)
    guard (response as? HTTPURLResponse)?.statusCode==206,data.count==256 else {throw URLError(.badServerResponse)}
    _=try await client.request("PUT","/api/media/playback/"+play.sessionId+"/progress",body:JSONEncoder().encode(["positionMs":1000]))
}
