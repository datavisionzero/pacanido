import Pacanido
import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

struct Record: Decodable { let videoId: String? }
struct Playback: Decodable { let url:String; let sessionId:String }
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
    guard files.count == 1, let id = files.first?.videoId else { throw URLError(.resourceUnavailable) }
    let video = try await client.providerVideo(library, id: id)
    guard !video.generated, video.matchConfidence == .exact else { throw URLError(.badServerResponse) }
} else {
    let client=Client(base:base)
    try await client.login(username:env("USERNAME"),password:env("PASSWORD"))
    let root="/api/media/libraries/"+library
    guard try await client.libraries().first(where: { $0.id == library })?.hasShare == false else {
        throw URLError(.resourceUnavailable)
    }
    let page = try await client.directories(library)
    let list = try await client.videos(library, search: "Signal study", directory: page.path, includeSubdirectories: true)
    guard let video = list.first, !video.generated, video.matchConfidence == .exact else {
        throw URLError(.resourceUnavailable)
    }
    let details = try await client.video(library, id: video.id)
    let versions = try await client.versions(library, video: video.id)
    guard !details.generated, details.matchConfidence == .exact, let file = versions.first,
          file.directory == page.path, !file.generated, file.matchConfidence == .exact else {
        throw URLError(.badServerResponse)
    }
    let session=try await client.request("POST",root+"/files/"+file.id+"/play")
    let play=try decoder.decode(Playback.self,from:session)
    var request=URLRequest(url:URL(string:play.url,relativeTo:base)!)
    request.setValue("bytes=0-255",forHTTPHeaderField:"Range")
    let (data,response)=try await URLSession.shared.data(for:request)
    guard (response as? HTTPURLResponse)?.statusCode==206,data.count==256 else {throw URLError(.badServerResponse)}
    _=try await client.request("PUT","/api/media/playback/"+play.sessionId+"/progress",body:JSONEncoder().encode(["positionMs":1000]))
}
