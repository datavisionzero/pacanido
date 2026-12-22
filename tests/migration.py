"""Verify pre-migration SQLite backup and refusal to write to a newer database."""
import os
import secrets
import sqlite3
import subprocess
import tempfile
from pathlib import Path

root=Path(__file__).resolve().parents[1]
subprocess.run(["dotnet","build","src/Pacanido","--no-restore"],cwd=root,check=True,stdout=subprocess.DEVNULL)
with tempfile.TemporaryDirectory() as temp:
    env={**os.environ,"PACANIDO_DATA":temp}
    command=["dotnet",str(root/"src/Pacanido/bin/Debug/net10.0/Pacanido.dll")]
    def cli(operation):
        return subprocess.run(command+[operation,"operator"],env=env,cwd=temp,input=secrets.token_urlsafe(24)+"\n",
                              text=True,capture_output=True)
    assert cli("create-admin").returncode==0
    database=Path(temp)/"pacanido.sqlite"
    with sqlite3.connect(database) as db:
        current=db.execute("PRAGMA user_version").fetchone()[0]
        server=db.execute("SELECT id FROM installation").fetchone()[0]
        db.execute("DROP TRIGGER sync_folder_state")
        db.execute("DROP TRIGGER shareGrantRemoved")
        db.execute("DROP TRIGGER shareSourceDisabled")
        share_tables = ("sharePins", "metashare", "shareRecords", "shareRedirects")
        for table in share_tables:
            db.execute(f"DROP TABLE {table}")
        for table in ("sourceLinks", "sourceHashes", "sourcePayloads", "sourceRecords", "sourceSync", "metadataSources"):
            db.execute(f"DROP TABLE {table}")
        db.execute("DROP TABLE libraryPreferences")
        db.execute("ALTER TABLE sprites DROP COLUMN format")
        db.execute("ALTER TABLE librarySources DROP COLUMN matchMode")
        db.execute("ALTER TABLE librarySources DROP COLUMN matchGeneration")
        db.execute("ALTER TABLE catalogSources DROP COLUMN recheckDays")
        # The current trigger reads publisherRevision; older schemas had none that did.
        db.execute("DROP TRIGGER sync_profile_selection")
        db.execute("ALTER TABLE profiles DROP COLUMN publisherRevision")
        db.execute("""INSERT INTO profiles(id,definition,revision,name,source) VALUES('org.example.legacy','{"labels":{}}',4,'Legacy','admin')""")
        db.execute(f"PRAGMA user_version={current-1}")
    result=cli("reset-admin")
    assert result.returncode==0,result.stderr
    backups=list(Path(temp).glob("before-schema-*.sqlite"))
    assert len(backups)==1
    with sqlite3.connect(backups[0]) as copy:
        assert copy.execute("PRAGMA integrity_check").fetchone()[0]=="ok"
        assert copy.execute("PRAGMA user_version").fetchone()[0]==current-1
        assert all(row[1]!="format" for row in copy.execute("PRAGMA table_info(sprites)"))
    with sqlite3.connect(database) as db:
        assert db.execute("SELECT id FROM installation").fetchone()[0]==server
        assert db.execute("PRAGMA user_version").fetchone()[0]==current
        assert [row[1] for row in db.execute("PRAGMA table_info(libraryPreferences)")] == ["user","library","videoCardSecondaryField"]
        assert all(db.execute(f"PRAGMA table_info({table})").fetchall() for table in ("metadataSources", "sourceSync", "sourceRecords", "sourceHashes", "sourcePayloads", "sourceLinks"))
        assert not db.execute("SELECT name FROM sqlite_master WHERE name LIKE 'editor%' OR name IN ('handovers','shareDecisions','shareLinkProof','retries')").fetchall()
        assert "intervalMinutes" in {row[1] for row in db.execute("PRAGMA table_info(sourceSync)")}
        assert {"matchMode", "matchGeneration"} <= {row[1] for row in db.execute("PRAGMA table_info(librarySources)")}
        # Sources from before the timed recheck never ask again on their own.
        assert [row[4] for row in db.execute("PRAGMA table_info(catalogSources)") if row[1]=="recheckDays"] == ["0"]
        assert all(not db.execute(f"SELECT * FROM {table}").fetchall() for table in share_tables)
        assert not db.execute("PRAGMA foreign_key_check").fetchall()
        assert any(row[1]=="format" for row in db.execute("PRAGMA table_info(sprites)"))
        # Profiles from before publisher revisions keep their local revision and have none from a publisher.
        assert db.execute("SELECT revision,publisherRevision FROM profiles WHERE id='org.example.legacy'").fetchone()==(4,None)
        assert db.execute("SELECT publisherRevision FROM profiles WHERE id='org.pacanido.standard'").fetchone()==(None,)
        assert "publisherRevision" in db.execute("SELECT sql FROM sqlite_master WHERE name='sync_profile_selection'").fetchone()[0]
        db.execute(f"PRAGMA user_version={current+1}")
        original=db.execute("SELECT password FROM users").fetchone()[0]
    assert cli("reset-admin").returncode!=0
    with sqlite3.connect(database) as db: assert db.execute("SELECT password FROM users").fetchone()[0]==original
print("Migration backup integrity, preserved installation identity, column migration and newer-schema write refusal passed.")
