import {Pacanido} from './client.ts';

const env=process.env;
const client=new Pacanido(env.PACANIDO_BASE_URL!,env.PACANIDO_PROVIDER_KEY);
const library=env.PACANIDO_LIBRARY!;
if (process.argv[2]==='provider') {
  const files=await client.files(library,env.PACANIDO_OSHASH!);
  if(files.length!==1 || !files[0].videoId) throw new Error('Expected one assigned file.');
  const video=await client.providerVideo(library,files[0].videoId);
  if(video.generated || video.matchConfidence!=='exact') throw new Error('Expected an exact match.');
} else {
  await client.login(env.PACANIDO_USERNAME!,env.PACANIDO_PASSWORD!);
  const lib=(await client.libraries()).find(l=>l.id===library);
  if(!lib || lib.hasShare!==false) throw new Error('Expected a library without a share.');
  const {path}=await client.directories(library);
  const [video]=await client.videos(library,{search:'Signal study',directory:path,includeSubdirectories:true});
  const details=await client.video(library,video.id);
  const [file]=await client.versions(library,video.id);
  if([video,details,file].some(item=>item.generated || item.matchConfidence!=='exact') || file.directory!==path)
    throw new Error('Expected matched versions at the top level.');
  const play=await client.play(library,file.id);
  const response=await fetch(new URL(play.url,client.base),{headers:{Range:'bytes=0-255'}});
  if(response.status!==206 || (await response.arrayBuffer()).byteLength!==256) throw new Error('Direct Play range failed.');
  await client.report(play.sessionId,1000);
}
