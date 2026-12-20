using System.Net.Http.Headers;
using Pacanido.Client;
static string Env(string key)=>Environment.GetEnvironmentVariable("PACANIDO_"+key)??throw new InvalidOperationException(key+" is required");
using var http=new HttpClient{BaseAddress=new Uri(Env("BASE_URL"))};
var lib=Env("LIBRARY");
if(args is ["provider"])
{
    var client=new PacanidoClient(http,Env("PROVIDER_KEY"));
    var root="/api/provider/libraries/"+lib;
    var files=await client.RequestAsync(HttpMethod.Get,root+"/files?oshash="+Uri.EscapeDataString(Env("OSHASH")));
    var file=files!.AsArray().Single()!;
    var id = file["videoId"]?.GetValue<string>() ?? throw new InvalidDataException("Expected an assigned file.");
    var video = await client.ProviderVideoAsync(lib, id);
    if (video.Generated || video.MatchConfidence != MatchConfidence.Exact) throw new InvalidDataException("Expected an exact match.");
}
else
{
    var client=new PacanidoClient(http);
    await client.LoginAsync(Env("USERNAME"),Env("PASSWORD"));
    var root="/api/media/libraries/"+lib;
    if ((await client.LibrariesAsync()).Single(l => l.Id == lib).HasShare) throw new InvalidDataException("Unexpected share.");
    var page = await client.DirectoriesAsync(lib);
    var video = (await client.VideosAsync(lib, search: "Signal study", directory: page.Path, includeSubdirectories: true)).Single();
    var details = await client.VideoAsync(lib, video.Id);
    var version = (await client.VersionsAsync(lib, video.Id)).First();
    if (video != details || video.Generated || version.Generated || version.Directory != page.Path
        || video.MatchConfidence != MatchConfidence.Exact || version.MatchConfidence != MatchConfidence.Exact)
        throw new InvalidDataException("Expected matched versions at the top level.");
    var play=await client.RequestAsync(HttpMethod.Post,root+"/files/"+version.Id+"/play");
    using var request=new HttpRequestMessage(HttpMethod.Get,(string)play!["url"]);
    request.Headers.Range=new RangeHeaderValue(0,255);
    using var response=await http.SendAsync(request);
    if((int)response.StatusCode!=206 || (await response.Content.ReadAsByteArrayAsync()).Length!=256) throw new IOException("Direct Play range failed.");
    await client.RequestAsync(HttpMethod.Put,"/api/media/playback/"+play["sessionId"]+"/progress",new {positionMs=1000});
}
