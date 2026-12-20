import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

public struct APIError: Error {
    public let status: Int
    public let code, message: String
    public let field: String?
    public init(status: Int, code: String, message: String, field: String? = nil) {
        self.status = status; self.code = code; self.message = message; self.field = field
    }
}
struct ErrorBody: Decodable { let code, message: String; let field: String? }
public enum MatchConfidence: String, Decodable, Sendable {
    case exact, probable
}
public struct Library: Decodable, Sendable {
    public let id, name, profileId: String
    public let hasShare: Bool
}
public struct Video: Decodable, Sendable {
    public let id, title: String
    public let generated: Bool
    public let matchConfidence: MatchConfidence?
}
public struct VideoVersion: Decodable, Sendable {
    public let id, directory: String
    public let versionLabel: String?
    public let positionMs: Int64
    public let generated: Bool
    public let matchConfidence: MatchConfidence?
}
public struct MediaDirectory: Decodable, Sendable {
    public let name, path: String
    public let videoCount, directVideoCount: Int
    public let hasSubdirectories: Bool
}
public struct DirectoryPage: Decodable, Sendable {
    public let path: String
    public let items: [MediaDirectory]
}

public actor Client {
    public static let apiMajor = 3
    let base: URL
    var credential: String?
    public init(base: URL, token: String? = nil) { self.base = base; credential = token }
    public func request(_ method: String, _ path: String, body: Data? = nil) async throws -> Data {
        guard path.hasPrefix("/api/"), let url = URL(string:path,relativeTo:base) else { throw URLError(.badURL) }
        var req = URLRequest(url:url)
        req.httpMethod = method
        req.httpBody = body
        req.setValue("application/json", forHTTPHeaderField:"Content-Type")
        if let credential { req.setValue("Bearer "+credential, forHTTPHeaderField:"Authorization") }
        let (data,response) = try await URLSession.shared.data(for:req)
        guard let http = response as? HTTPURLResponse, (200..<300).contains(http.statusCode) else {
            // Proxies and unmatched routes answer with empty or HTML bodies.
            let status = (response as? HTTPURLResponse)?.statusCode ?? 0
            if let body = try? JSONDecoder().decode(ErrorBody.self,from:data) {
                throw APIError(status:status, code:body.code, message:body.message, field:body.field)
            }
            throw APIError(status:status, code:"http_error", message:"Request failed (\(status)).")
        }
        return data
    }
    public func login(username:String,password:String) async throws {
        let body = try JSONEncoder().encode(["username":username,"password":password])
        let data = try await request("POST","/api/login",body:body)
        credential = try JSONDecoder().decode([String:String].self,from:data)["token"]
    }

    private func escape(_ value: String) throws -> String {
        let safe = CharacterSet.alphanumerics.union(CharacterSet(charactersIn: "-._~"))
        guard let escaped = value.addingPercentEncoding(withAllowedCharacters: safe) else { throw URLError(.badURL) }
        return escaped
    }

    private func read<T: Decodable>(_ path: String) async throws -> T {
        try JSONDecoder().decode(T.self, from: await request("GET", path))
    }

    public func libraries() async throws -> [Library] {
        try await read("/api/media/libraries")
    }

    public func directories(_ library: String, parent: String = "") async throws -> DirectoryPage {
        try await read("/api/media/libraries/\(escape(library))/directories?parent=\(escape(parent))")
    }

    public func videos(_ library: String, search: String? = nil, directory: String? = nil,
                       includeSubdirectories: Bool = false, offset: Int = 0, limit: Int = 100) async throws -> [Video] {
        var path = try "/api/media/libraries/\(escape(library))/videos?offset=\(offset)&limit=\(limit)"
        if let search { path += try "&search=" + escape(search) }
        if let directory { path += try "&directory=" + escape(directory) }
        if includeSubdirectories { path += "&includeSubdirectories=true" }
        return try await read(path)
    }

    public func video(_ library: String, id: String) async throws -> Video {
        try await read("/api/media/libraries/\(escape(library))/videos/\(escape(id))")
    }

    public func versions(_ library: String, video: String) async throws -> [VideoVersion] {
        try await read("/api/media/libraries/\(escape(library))/videos/\(escape(video))/versions")
    }

    public func providerVideo(_ library: String, id: String) async throws -> Video {
        try await read("/api/provider/libraries/\(escape(library))/videos/\(escape(id))")
    }
}
