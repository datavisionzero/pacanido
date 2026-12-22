# Library profiles

Every library uses one profile. It defines labels, the source of each external ID and the meaning of coded values. The default profile `org.pacanido.standard` ships with the server and is reserved.

A [bound Metashare library](../docs/metashare.md) follows the profile published by its share. For an independent catalog, open **System → Profiles → Add profile** and select a JSON file or enter its URL. Select the profile on the library's **Metadata** tab. You can switch profiles while no record uses profile-specific fields, coded values or external IDs. Enabled metadata sources must support the new profile.

## File format

```json
{
  "id": "org.example.archive",
  "name": "Archive",
  "description": "Catalog of recorded interviews",
  "publisherRevision": 3,
  "definition": {
    "labels": {
      "videos.title": "Interview",
      "people.customString1": "Department"
    },
    "externalIds": {
      "people.externalId1": "Archive ID"
    },
    "codes": {
      "people.genderId": {
        "1": { "meaning": "Woman" },
        "2": { "meaning": "Man" }
      }
    }
  }
}
```

- Choose a stable `id` of up to 100 ASCII letters, digits, dots, underscores or hyphens. The first character must be a letter or digit. The display `name` has up to 100 characters. The optional `description` has up to 1,000.
- The `definition` object accepts `labels`, `externalIds` and `codes`. Each uses field paths such as `videos.title` or `people.externalId1`. Omit unused sections. Labels and external ID sources are strings.
- Code keys are decimal integers in canonical form, such as `1` or `-2`. Each has a string `meaning`. Set `deprecated` to `true` to retire a code while keeping the meaning of existing records.
- To update a profile, upload a new file under the same ID or use **Check for update** for a saved URL. Preserve existing external ID sources and code meanings. Incompatible changes require a new profile ID.

## Profile revisions

The local `revision` starts at 1. Changing the definition or its publisher revision increments it once. It determines the profile ETag, change events and sidecar export revision. A change to the display name or description alone leaves it unchanged.

The optional `publisherRevision` is an integer from 1 through 9,007,199,254,740,991. Increase it for each published change. [Metadata Source requirements](metadata-source-v1.md#profile-revisions) use this number. For example, a fresh installation can meet a requirement of 3 immediately by loading publisher revision 3 at local revision 1. For an unversioned profile, the server compares its local revision, which may differ across installations.

| Installed publisher revision | Incoming file | Result |
| --- | --- | --- |
| None | First numbered revision | The server adopts the number after compatibility checks. |
| 3 | 3 with the same definition | The local revision stays the same. JSON object key order is irrelevant. |
| 3 | 3 with a different definition | The server returns `profile_revision_conflict`. |
| 3 | 7 | A compatible update advances the local revision once. Skipped numbers are allowed. |
| 7 | 5 | The server returns `profile_rollback`. |
| 7 | No publisher revision | The same definition keeps revision 7. A different definition returns `profile_unversioned`. |

A rejected update leaves the installed profile unchanged. Media and provider clients can [read the selected profile](README.md#provider-workflow) and refresh cached labels after a profile change.
