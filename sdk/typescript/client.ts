/** pacanido HTTP API v1 client. */
export class ApiError extends Error {
  status:number; code:string; field?:string;
  constructor(status:number,code:string,message:string,field?:string) { super(message); this.status=status; this.code=code; this.field=field; }
}
export class Pacanido {
  static readonly apiMajor = 1;
  readonly base:string; private token?:string;
  constructor(base:string,token?:string) {this.base=base;this.token=token;}
  private async request<T>(path: string, method='GET', body?: unknown, signal?: AbortSignal): Promise<T> {
    const headers: Record<string,string>={'Content-Type':'application/json'};
    if (this.token) headers.Authorization='Bearer '+this.token;
    const response=await fetch(new URL(path,this.base),{method,headers,body:JSON.stringify(body),signal});
    if (!response.ok) {
      // Proxies and unmatched routes answer with empty or HTML bodies.
      let error:unknown;
      try { error=JSON.parse(await response.text()); } catch { /* not a server error document */ }
      // A JSON body that is null, an array or a primitive is not an error document either.
      const e=(error&&typeof error==='object'&&!Array.isArray(error)?error:{}) as Record<string,unknown>;
      const text=(value:unknown)=>typeof value==='string'?value:undefined;
      throw new ApiError(response.status,text(e.code)??'http_error',text(e.message)??`Request failed (${response.status}).`,text(e.field));
    }
    return response.status===204 ? undefined as T : response.json();
  }
  async login(username:string,password:string,signal?:AbortSignal) {
    const session=await this.request<{token:string}>('/api/login','POST',{username,password},signal);
    this.token=session.token;
  }
  files(library:string,oshash:string,signal?:AbortSignal) {
    return this.request<{id:string;revision:number}[]>('/api/provider/libraries/'+encodeURIComponent(library)+'/files?'+new URLSearchParams({oshash}),'GET',undefined,signal);
  }
  /** Creates a video owned by this API key. Pass locked:true to keep later plugin results from replacing it. */
  createVideo(library:string,title:string,files:{id:string;revision:number;versionLabel?:string}[],options:{locked?:boolean}={},signal?:AbortSignal) {
    return this.request<{id:string}>('/api/provider/libraries/'+encodeURIComponent(library)+'/videos','POST',{title,files,...options},signal);
  }
  videos(library:string,search:string,signal?:AbortSignal) {
    return this.request<{id:string;title:string}[]>('/api/media/libraries/'+encodeURIComponent(library)+'/videos?'+new URLSearchParams({search}),'GET',undefined,signal);
  }
  versions(library:string,video:string,signal?:AbortSignal) {
    return this.request<{id:string;positionMs:number}[]>('/api/media/libraries/'+encodeURIComponent(library)+'/videos/'+encodeURIComponent(video)+'/versions','GET',undefined,signal);
  }
  play(library:string,file:string,signal?:AbortSignal) {
    return this.request<{url:string;sessionId:string;positionMs:number}>('/api/media/libraries/'+encodeURIComponent(library)+'/files/'+encodeURIComponent(file)+'/play','POST',undefined,signal);
  }
  report(session:string,positionMs:number,signal?:AbortSignal) {
    return this.request<void>('/api/media/playback/'+encodeURIComponent(session)+'/progress','PUT',{positionMs},signal);
  }
}
