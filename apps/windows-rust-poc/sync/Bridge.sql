-- Install only after explicit history sync consent. Both writers use the same WAL.
CREATE TABLE IF NOT EXISTS rust_out(
    seq INTEGER PRIMARY KEY, content TEXT NOT NULL, op TEXT NOT NULL, at INTEGER, star INTEGER);
CREATE TABLE IF NOT EXISTS rust_in(content TEXT PRIMARY KEY);
CREATE TABLE IF NOT EXISTS rust_importing(flag INTEGER);
INSERT INTO rust_out(content,op,at,star)
    SELECT iif(body IS NULL,'image:','text:')||lower(hex(digest)), 'seed', captured*1000, favorite
    FROM history WHERE removed=0 AND NOT EXISTS(SELECT 1 FROM sqlite_master WHERE name='rust_new')
    ORDER BY revision;
CREATE TRIGGER IF NOT EXISTS rust_new AFTER INSERT ON history
WHEN NOT EXISTS(SELECT 1 FROM rust_importing)
BEGIN
    INSERT INTO rust_out(content,op,at,star) VALUES(
        iif(NEW.body IS NULL,'image:','text:')||lower(hex(NEW.digest)), 'copy',NEW.captured*1000,NEW.favorite);
END;
CREATE TRIGGER IF NOT EXISTS rust_change AFTER UPDATE ON history
WHEN NOT EXISTS(SELECT 1 FROM rust_importing)
BEGIN
    INSERT INTO rust_out(content,op,at,star) VALUES(
        iif(NEW.body IS NULL,'image:','text:')||lower(hex(NEW.digest)),
        CASE WHEN NEW.removed THEN 'delete' WHEN OLD.removed AND NEW.revision=OLD.revision THEN 'restore'
             WHEN NEW.revision<>OLD.revision THEN 'copy' ELSE 'star' END,NEW.captured*1000,NEW.favorite);
END;
CREATE TRIGGER IF NOT EXISTS rust_add AFTER INSERT ON items
BEGIN INSERT INTO rust_in VALUES(NEW.content_id) ON CONFLICT DO NOTHING; END;
CREATE TRIGGER IF NOT EXISTS rust_update AFTER UPDATE ON items
WHEN OLD.state<>NEW.state OR OLD.last_at<>NEW.last_at OR OLD.favorite<>NEW.favorite
BEGIN INSERT INTO rust_in VALUES(NEW.content_id) ON CONFLICT DO NOTHING; END;
