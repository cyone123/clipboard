CREATE TABLE IF NOT EXISTS dav_config(singleton INTEGER PRIMARY KEY CHECK(singleton=1),
    endpoint TEXT, directory TEXT, user TEXT, secret BLOB, account TEXT, automatic INTEGER, blocked INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS dav_gate(account TEXT PRIMARY KEY,start INTEGER,count INTEGER,until INTEGER);
CREATE TABLE IF NOT EXISTS dav_library(account TEXT PRIMARY KEY,repo TEXT,last INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS dav_cursor(repo TEXT,writer TEXT,seq INTEGER,PRIMARY KEY(repo,writer));
CREATE TABLE IF NOT EXISTS dav_publish(repo TEXT PRIMARY KEY,seq INTEGER DEFAULT 0,
    position INTEGER DEFAULT 0,frozen BLOB,stop INTEGER);
CREATE TABLE IF NOT EXISTS dav_ack(repo TEXT,hash TEXT,PRIMARY KEY(repo,hash));

-- Old installations without a profile row keep their v1 selection.
CREATE TABLE IF NOT EXISTS dav_profile(account TEXT PRIMARY KEY, version INTEGER, quota TEXT);
CREATE TABLE IF NOT EXISTS dav_cap(account TEXT PRIMARY KEY, direct INTEGER);
CREATE TABLE IF NOT EXISTS dav_dirs(account TEXT,path TEXT,PRIMARY KEY(account,path));
CREATE TABLE IF NOT EXISTS dav_retry(repo TEXT,hash TEXT,until INTEGER,PRIMARY KEY(repo,hash));
CREATE TABLE IF NOT EXISTS dav2_out(repo TEXT,writer TEXT,seq INTEGER DEFAULT 0,position INTEGER DEFAULT 0,
    frozen BLOB,checksum TEXT,head BLOB,stop INTEGER,PRIMARY KEY(repo,writer));
CREATE TABLE IF NOT EXISTS dav2_pin(repo TEXT,writer TEXT,hash TEXT,data BLOB,PRIMARY KEY(repo,writer,hash));
CREATE TABLE IF NOT EXISTS dav2_repair(repo TEXT,hash TEXT,event TEXT,PRIMARY KEY(repo,hash));
CREATE TABLE IF NOT EXISTS dav_migration(source TEXT PRIMARY KEY, snapshot TEXT, missing INTEGER, target TEXT);
CREATE TABLE IF NOT EXISTS dav2_init(account TEXT PRIMARY KEY, candidate TEXT);
