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
public actor Client {
    public static let apiMajor = 1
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
}
