static class ProviderStatus
{
    public static void Map(WebApplication app, Database store)
    {
        app.MapGet("/api/provider/libraries", (HttpContext ctx) =>
        {
            using var db = store.Open();
            var provider = Access.Provider(ctx, db);
            return db.Rows("""
                SELECT l.id,l.name,a.writable FROM providerAccess a JOIN libraries l ON l.id=a.library
                WHERE a.provider=$provider ORDER BY l.name,l.id
                """, ("provider", provider)).Select(row => new
                {
                    id = (string)row["id"]!, name = (string)row["name"]!, writable = (long)row["writable"]! != 0
                }).ToArray();
        });
        app.MapGet("/api/provider/libraries/{library}/scan-status", (HttpContext ctx, string library) =>
        {
            using var db = store.Open();
            Access.Library(ctx, db, library, true);
            using var tx = db.BeginTransaction(deferred: true);
            var folders = db.Rows("""
                SELECT count(*) AS total,coalesce(sum(reachable),0) AS reachable,
                coalesce(sum(NOT reachable),0) AS unreachable,max(lastScan) AS lastScan,
                CASE WHEN count(*)=count(lastSuccessfulScan) THEN min(lastSuccessfulScan) END AS lastSuccessfulScan,
                coalesce(sum(activeScan IS NOT NULL),0) AS scanning
                FROM folders WHERE library=$lib AND NOT removed
                """, ("lib", library))[0];
            var files = db.Rows("""
                SELECT count(*) AS total,coalesce(sum(NOT f.missing AND d.reachable),0) AS available,
                coalesce(sum(f.missing),0) AS missing,
                coalesce(sum(NOT f.missing AND NOT d.reachable),0) AS folderUnavailable,
                coalesce(sum(f.oshash IS NOT NULL),0) AS readyOsHash,
                coalesce(sum(f.oshash IS NULL),0) AS withoutOsHash,
                coalesce(sum(NOT f.missing AND d.reachable AND f.oshash IS NOT NULL),0) AS availableWithOsHash
                FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=$lib
                """, ("lib", library))[0];
            var pending = (long)db.Rows("""
                SELECT count(*) AS count FROM files f JOIN folders d ON d.id=f.folder JOIN libraries l ON l.id=d.library
                WHERE l.id=$lib AND d.reachable AND NOT f.missing AND
                ((f.analysis IS NULL AND f.analysisError IS NULL) OR (f.oshash IS NULL AND f.hashError IS NULL)
                OR (l.sha256 AND f.sha256 IS NULL AND f.shaError IS NULL)
                OR (f.analysis IS NOT NULL AND f.video IS NOT NULL AND
                    ((l.previewEnabled AND NOT EXISTS(SELECT 1 FROM previews WHERE video=f.video)
                        AND NOT EXISTS(SELECT 1 FROM imageErrors WHERE file=f.id AND step='preview'))
                    OR (l.spritesEnabled AND NOT EXISTS(SELECT 1 FROM sprites WHERE file=f.id)
                        AND NOT EXISTS(SELECT 1 FROM imageErrors WHERE file=f.id AND step='sprites')))))
                """, ("lib", library))[0]["count"]!;
            var paused = (long)db.Rows("SELECT paused FROM worker WHERE id=1")[0]["paused"]! != 0;
            var active = Scanner.ActiveProcessing(library);
            tx.Commit();
            return new
            {
                libraryId = library,
                lastScan = (long?)folders["lastScan"], lastSuccessfulScan = (long?)folders["lastSuccessfulScan"],
                scanning = (long)folders["scanning"]! > 0,
                processing = new { state = active > 0 ? "running" : paused ? "paused" : pending > 0 ? "pending" : "idle", paused, activeFiles = active, pendingFiles = pending },
                folders = new { total = (long)folders["total"]!, reachable = (long)folders["reachable"]!, unreachable = (long)folders["unreachable"]! },
                files = new { total = (long)files["total"]!, available = (long)files["available"]!, missing = (long)files["missing"]!, folderUnavailable = (long)files["folderUnavailable"]!, readyOsHash = (long)files["readyOsHash"]!, withoutOsHash = (long)files["withoutOsHash"]!, availableWithOsHash = (long)files["availableWithOsHash"]! }
            };
        });
    }
}
