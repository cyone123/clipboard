-- One immutable body per digest. Only the metadata moves between live and undo states.
CREATE TABLE content(digest BLOB PRIMARY KEY,thumb BLOB,body TEXT,png BLOB);
INSERT INTO content SELECT digest,thumb,body,png FROM history;
CREATE TABLE entries(
    id INTEGER PRIMARY KEY AUTOINCREMENT,digest BLOB UNIQUE NOT NULL REFERENCES content(digest),
    title TEXT NOT NULL,source TEXT NOT NULL,detail TEXT NOT NULL,
    captured INTEGER NOT NULL,revision INTEGER NOT NULL,
    favorite INTEGER NOT NULL DEFAULT 0,removed INTEGER NOT NULL DEFAULT 0,millis INTEGER NOT NULL DEFAULT 0);
INSERT INTO entries SELECT id,digest,title,source,detail,captured,revision,favorite,removed,millis FROM history;
DROP TABLE history;
ALTER TABLE entries RENAME TO history;
CREATE INDEX recent ON history(revision DESC);
CREATE INDEX history_copy_order ON history(captured DESC,millis DESC,revision DESC,id DESC);
CREATE TABLE snapshots(id INTEGER PRIMARY KEY AUTOINCREMENT,digest BLOB UNIQUE NOT NULL REFERENCES content(digest),
    title TEXT,source TEXT,detail TEXT,captured INTEGER,position INTEGER);
CREATE VIEW readable AS
    SELECT id,title,source,detail,captured,favorite,removed,thumb,body,png FROM history JOIN content USING(digest)
    UNION ALL
    SELECT -id,title,source,detail,captured,0,0,thumb,body,png FROM snapshots JOIN content USING(digest);
CREATE TRIGGER release_history AFTER DELETE ON history BEGIN
    DELETE FROM content WHERE digest=OLD.digest AND NOT EXISTS(SELECT 1 FROM snapshots WHERE digest=OLD.digest);
END;
CREATE TRIGGER release_snapshot AFTER DELETE ON snapshots BEGIN
    DELETE FROM content WHERE digest=OLD.digest AND NOT EXISTS(SELECT 1 FROM history WHERE digest=OLD.digest);
END;
