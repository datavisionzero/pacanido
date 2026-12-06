/** pacanido HTTP API v1 client. */
export class ApiError extends Error {
  status:number; code:string; field?:string;
  constructor(status:number,code:string,message:string,field?:string) { super(message); this.status=status; this.code=code; this.field=field; }
}
export class Pacanido {
  static readonly apiMajor = 1;
  readonly base:string; private token?:string;
  constructor(base:string,token?:string) {this.base=base;this.token=token;}
  private async request<T>(path: string, method='GET', body?: unknown): Promise<T> {
    const headers: Record<string,string>={'Content-Type':'application/json'};
    if (this.token) headers.Authorization='Bearer '+this.token;
    const response=await fetch(new URL(path,this.base),{method,headers,body:JSON.stringify(body)});
    if (!response.ok) {
      // Proxies and unmatched routes answer with empty or HTML bodies.
      let error:{code?:string;message?:string;field?:string}={};
      try { error=JSON.parse(await response.text()); } catch { /* not a server error document */ }
      throw new ApiError(response.status,error.code??'http_error',error.message??`Request failed (${response.status}).`,error.field);
    }
    return response.status===204 ? undefined as T : response.json();
  }
  async login(username:string,password:string) {
    const session=await this.request<{token:string}>('/api/login','POST',{username,password});
    this.token=session.token;
  }
  files(library:string,oshash:string) {
    return this.request<{id:string;revision:number}[]>('/api/provider/libraries/'+encodeURIComponent(library)+'/files?'+new URLSearchParams({oshash}));
  }
  createVideo(library:string,providerProfileId:string,title:string,files:{id:string;revision:number;versionLabel?:string}[]) {
    return this.request<{id:string}>('/api/provider/libraries/'+encodeURIComponent(library)+'/videos','POST',{providerProfileId,title,files});
  }
  videos(library:string,search:string) {
    return this.request<{id:string;title:string}[]>('/api/media/libraries/'+encodeURIComponent(library)+'/videos?'+new URLSearchParams({search}));
  }
  versions(library:string,video:string) {
    return this.request<{id:string;positionMs:number}[]>('/api/media/libraries/'+encodeURIComponent(library)+'/videos/'+encodeURIComponent(video)+'/versions');
  }
  play(library:string,file:string) {
    return this.request<{url:string;sessionId:string;positionMs:number}>('/api/media/libraries/'+encodeURIComponent(library)+'/files/'+encodeURIComponent(file)+'/play','POST');
  }
  report(session:string,positionMs:number) {
    return this.request<void>('/api/media/playback/'+encodeURIComponent(session)+'/progress','PUT',{positionMs});
  }
}
