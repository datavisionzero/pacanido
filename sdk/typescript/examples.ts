import {Pacanido} from './client.ts';

const env=process.env;
const client=new Pacanido(env.PACANIDO_BASE_URL!,env.PACANIDO_PROVIDER_KEY);
const library=env.PACANIDO_LIBRARY!;
if (process.argv[2]==='provider') {
  const files=await client.files(library,env.PACANIDO_OSHASH!);
  if(files.length!==1) throw new Error('Expected one matching file.');
  await client.createVideo(library,env.PACANIDO_PROFILE!,'SDK sample',files.map(({id,revision})=>({id,revision})));
} else {
  await client.login(env.PACANIDO_USERNAME!,env.PACANIDO_PASSWORD!);
  const [video]=await client.videos(library,'SDK sample');
  const [file]=await client.versions(library,video.id);
  const play=await client.play(library,file.id);
  const response=await fetch(new URL(play.url,client.base),{headers:{Range:'bytes=0-255'}});
  if(response.status!==206 || (await response.arrayBuffer()).byteLength!==256) throw new Error('Direct Play range failed.');
  await client.report(play.sessionId,1000);
}
