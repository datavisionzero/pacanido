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
    await client.RequestAsync(HttpMethod.Post,root+"/videos",new {title="SDK sample",providerProfileId=Env("PROFILE"),files=new[]{new {id=(string)file["id"],revision=(int)file["revision"]}}});
}
else
{
    var client=new PacanidoClient(http);
    await client.LoginAsync(Env("USERNAME"),Env("PASSWORD"));
    var root="/api/media/libraries/"+lib;
    var videos=await client.RequestAsync(HttpMethod.Get,root+"/videos?search=SDK%20sample");
    var versions=await client.RequestAsync(HttpMethod.Get,root+"/videos/"+videos![0]!["id"]+"/versions");
    var play=await client.RequestAsync(HttpMethod.Post,root+"/files/"+versions![0]!["id"]+"/play");
    using var request=new HttpRequestMessage(HttpMethod.Get,(string)play!["url"]);
    request.Headers.Range=new RangeHeaderValue(0,255);
    using var response=await http.SendAsync(request);
    if((int)response.StatusCode!=206 || (await response.Content.ReadAsByteArrayAsync()).Length!=256) throw new IOException("Direct Play range failed.");
    await client.RequestAsync(HttpMethod.Put,"/api/media/playback/"+play["sessionId"]+"/progress",new {positionMs=1000});
}
