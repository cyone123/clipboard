-- The previous experimental host installed these on the same history table.
DROP TRIGGER IF EXISTS rust_new;
DROP TRIGGER IF EXISTS rust_change;
CREATE TABLE IF NOT EXISTS r_peers(id TEXT PRIMARY KEY,hello TEXT NOT NULL,address TEXT);
CREATE TABLE IF NOT EXISTS r_event(op TEXT PRIMARY KEY,origin TEXT,seq INTEGER,event TEXT,UNIQUE(origin,seq));
CREATE TABLE IF NOT EXISTS r_clock(origin TEXT PRIMARY KEY,cursor INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS r_life(content TEXT,life TEXT,dead INTEGER DEFAULT 0,asset TEXT,at INTEGER DEFAULT 0,
    star INTEGER DEFAULT 0,counter INTEGER DEFAULT 0,device TEXT DEFAULT '',PRIMARY KEY(content,life));
CREATE TABLE IF NOT EXISTS r_missing(hash TEXT PRIMARY KEY,asset TEXT,partial BLOB DEFAULT X'',received INTEGER DEFAULT 0,rejected INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS r_original(digest BLOB PRIMARY KEY,data BLOB);
CREATE TABLE IF NOT EXISTS r_ack(peer TEXT,hash TEXT,PRIMARY KEY(peer,hash));
CREATE TABLE IF NOT EXISTS r_pending(id INTEGER PRIMARY KEY,digest BLOB,op TEXT,at INTEGER,star INTEGER,kind TEXT);
CREATE TABLE IF NOT EXISTS r_import(flag INTEGER);
INSERT OR IGNORE INTO preferences VALUES('logical',0);
INSERT INTO r_pending(digest,op,at,star,kind)
SELECT digest,'seed',captured*1000+millis,favorite,iif((SELECT body IS NULL FROM content WHERE digest=history.digest),'image','text') FROM history
WHERE removed=0 AND NOT EXISTS(SELECT 1 FROM r_import) AND NOT EXISTS(SELECT 1 FROM sqlite_master WHERE name='r_new') ORDER BY revision;
DROP TRIGGER IF EXISTS r_new;
DROP TRIGGER IF EXISTS r_edit;
CREATE TRIGGER r_new AFTER INSERT ON history WHEN NOT EXISTS(SELECT 1 FROM r_import)
BEGIN
    INSERT INTO r_pending(digest,op,at,star,kind) VALUES(NEW.digest,'copy',NEW.captured*1000+NEW.millis,NEW.favorite,iif((SELECT body IS NULL FROM content WHERE digest=NEW.digest),'image','text'));
END;
CREATE TRIGGER r_edit AFTER UPDATE ON history WHEN NOT EXISTS(SELECT 1 FROM r_import)
BEGIN
    INSERT INTO r_pending(digest,op,at,star,kind) VALUES(NEW.digest,
        CASE WHEN NEW.removed THEN 'delete' WHEN NEW.revision<>OLD.revision THEN 'copy'
        WHEN OLD.removed THEN 'restore' ELSE 'favorite' END,NEW.captured*1000+NEW.millis,NEW.favorite,iif((SELECT body IS NULL FROM content WHERE digest=NEW.digest),'image','text'));
END;

CREATE TRIGGER IF NOT EXISTS r_forget AFTER DELETE ON history
BEGIN
    DELETE FROM r_original WHERE digest=OLD.digest;
    DELETE FROM r_ack WHERE hash=lower(hex(OLD.digest));
END;
