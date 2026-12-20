/** pacanido HTTP API client. */
export type MatchConfidence = 'exact' | 'probable' | null;
export interface Library { id: string; name: string; profileId: string; hasShare: boolean }
export interface Video { id: string; title: string; generated: boolean; matchConfidence: MatchConfidence }
export interface Version {
  id: string; versionLabel: string | null; positionMs: number; directory: string;
  generated: boolean; matchConfidence: MatchConfidence;
}
export interface Directory {
  name: string; path: string; videoCount: number; directVideoCount: number; hasSubdirectories: boolean;
}
export interface VideoQuery {
  search?: string; directory?: string; includeSubdirectories?: boolean; offset?: number; limit?: number;
}
export class ApiError extends Error {
  status:number; code:string; field?:string;
  constructor(status:number,code:string,message:string,field?:string) { super(message); this.status=status; this.code=code; this.field=field; }
}
export class Pacanido {
  static readonly apiMajor = 3;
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
    return this.request<{id:string;revision:number;videoId:string|null}[]>('/api/provider/libraries/'+encodeURIComponent(library)+'/files?'+new URLSearchParams({oshash}),'GET',undefined,signal);
  }
  providerVideo(library: string, video: string, signal?: AbortSignal) {
    return this.request<Video>('/api/provider/libraries/'+encodeURIComponent(library)+'/videos/'+encodeURIComponent(video),'GET',undefined,signal);
  }
  libraries(signal?: AbortSignal) {
    return this.request<Library[]>('/api/media/libraries','GET',undefined,signal);
  }
  directories(library: string, parent = '', signal?: AbortSignal) {
    return this.request<{path:string;items:Directory[]}>('/api/media/libraries/'+encodeURIComponent(library)+'/directories?'+new URLSearchParams({parent}),'GET',undefined,signal);
  }
  videos(library: string, query: VideoQuery = {}, signal?: AbortSignal) {
    const params = new URLSearchParams();
    for (const [key,value] of Object.entries(query)) if (value !== undefined) params.set(key,String(value));
    return this.request<Video[]>('/api/media/libraries/'+encodeURIComponent(library)+'/videos?'+params,'GET',undefined,signal);
  }
  video(library: string, video: string, signal?: AbortSignal) {
    return this.request<Video>('/api/media/libraries/'+encodeURIComponent(library)+'/videos/'+encodeURIComponent(video),'GET',undefined,signal);
  }
  versions(library:string,video:string,signal?:AbortSignal) {
    return this.request<Version[]>('/api/media/libraries/'+encodeURIComponent(library)+'/videos/'+encodeURIComponent(video)+'/versions','GET',undefined,signal);
  }
  play(library:string,file:string,signal?:AbortSignal) {
    return this.request<{url:string;sessionId:string;positionMs:number}>('/api/media/libraries/'+encodeURIComponent(library)+'/files/'+encodeURIComponent(file)+'/play','POST',undefined,signal);
  }
  report(session:string,positionMs:number,signal?:AbortSignal) {
    return this.request<void>('/api/media/playback/'+encodeURIComponent(session)+'/progress','PUT',{positionMs},signal);
  }
}
