using Microsoft.Data.Sqlite;

static class Preferences
{
    static void Language(string? value, string field)
    {
        if (value != null && (value.Length > 35 || !System.Text.RegularExpressions.Regex.IsMatch(value, "^[A-Za-z]{2,8}(-[A-Za-z0-9]{1,8})*$")))
            throw new ApiError(400, "invalid_language", "Supply a language tag.", field);
    }
    public static void Map(WebApplication app, Database store)
    {
        app.MapGet("/api/media/preferences", (HttpContext ctx) =>
        {
            using var db = store.Open();
            var user = Access.User(ctx, db);
            return db.Rows("SELECT audioLanguage,subtitleLanguage,subtitleMode FROM preferences WHERE user=$user", ("user", user)).FirstOrDefault()
                ?? new Dictionary<string, object?> { { "audioLanguage", null }, { "subtitleLanguage", null }, { "subtitleMode", "off" } };
        });
        app.MapPut("/api/media/preferences", (HttpContext ctx, PreferenceInput input) =>
        {
            using var db = store.Open();
            var user = Access.User(ctx, db);
            Language(input.AudioLanguage, "audioLanguage"); Language(input.SubtitleLanguage, "subtitleLanguage");
            if (input.SubtitleMode is not ("off" or "forced" or "preferred")) throw new ApiError(400, "invalid_mode", "Select off, forced or preferred.", "subtitleMode");
            db.Run("INSERT OR REPLACE INTO preferences VALUES($user,$audio,$subtitle,$mode)", ("user", user), ("audio", input.AudioLanguage), ("subtitle", input.SubtitleLanguage), ("mode", input.SubtitleMode));
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
        const string libraryPath = "/api/media/libraries/{library}/preferences";
        app.MapGet(libraryPath, (HttpContext ctx, string library) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            var row = db.Rows("SELECT videoCardSecondaryField FROM libraryPreferences WHERE user=$user AND library=$lib",
                ("user", user), ("lib", library)).FirstOrDefault();
            return new LibraryPreferences((string?)row?["videoCardSecondaryField"]);
        });
        app.MapPut(libraryPath, (HttpContext ctx, string library, LibraryPreferences input) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            var field = input.VideoCardSecondaryField;
            if (field == null)
                db.Run("DELETE FROM libraryPreferences WHERE user=$user AND library=$lib", ("user", user), ("lib", library));
            else
            {
                if (field != "releaseYear" && !Browse.RecordKinds.Contains(field) && !Browse.VideoFields.Contains(field))
                    throw new ApiError(400, "invalid_field", "Select a video card field or null.", "videoCardSecondaryField");
                db.Run("""
                    INSERT INTO libraryPreferences(user,library,videoCardSecondaryField) VALUES($user,$lib,$field)
                    ON CONFLICT(user,library) DO UPDATE SET videoCardSecondaryField=excluded.videoCardSecondaryField
                    """, ("user", user), ("lib", library), ("field", field));
            }
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status400BadRequest);
        const string path = "/api/media/libraries/{library}/files/{id}/tracks";
        app.MapGet(path, (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            return db.Rows("""
                SELECT audio,subtitle FROM trackChoices c JOIN files f ON c.file=f.id JOIN folders d ON d.id=f.folder
                WHERE c.user=$user AND c.file=$id AND d.library=$lib
                """, ("id", id), ("lib", library), ("user", user)).FirstOrDefault() ?? new Dictionary<string, object?>();
        });
        app.MapPut(path, (HttpContext ctx, string library, string id, TrackChoice input) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            if (db.Run("""
                INSERT OR REPLACE INTO trackChoices SELECT $user,f.id,$audio,$sub FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=$lib AND f.id=$id
                """, ("user", user), ("audio", input.Audio), ("sub", input.Subtitle), ("lib", library), ("id", id)) != 1)
                throw new ApiError(404, "unknown_file", "Media file was not found.");
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
    }
}
record PreferenceInput(string? AudioLanguage, string? SubtitleLanguage, string SubtitleMode);
record TrackChoice(string? Audio, string? Subtitle);
record LibraryPreferences([property: System.Text.Json.Serialization.JsonRequired] string? VideoCardSecondaryField);
