CREATE TABLE IF NOT EXISTS dav_config(singleton INTEGER PRIMARY KEY CHECK(singleton=1),
    endpoint TEXT, directory TEXT, user TEXT, secret BLOB, account TEXT, automatic INTEGER, blocked INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS dav_gate(account TEXT PRIMARY KEY,start INTEGER,count INTEGER,until INTEGER);
CREATE TABLE IF NOT EXISTS dav_library(account TEXT PRIMARY KEY,repo TEXT,last INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS dav_cursor(repo TEXT,writer TEXT,seq INTEGER,PRIMARY KEY(repo,writer));
CREATE TABLE IF NOT EXISTS dav_publish(repo TEXT PRIMARY KEY,seq INTEGER DEFAULT 0,
    position INTEGER DEFAULT 0,frozen BLOB,stop INTEGER);
CREATE TABLE IF NOT EXISTS dav_ack(repo TEXT,hash TEXT,PRIMARY KEY(repo,hash));
