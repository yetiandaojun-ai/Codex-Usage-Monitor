CREATE TABLE meta(k TEXT PRIMARY KEY,v TEXT NOT NULL) STRICT;
CREATE TABLE sources(
 src INTEGER PRIMARY KEY, name TEXT UNIQUE NOT NULL, archived INTEGER NOT NULL,
 stamp TEXT NOT NULL, cursor TEXT NOT NULL
) STRICT;
CREATE TABLE copies(
 src INTEGER NOT NULL, pos INTEGER NOT NULL, rid TEXT NOT NULL,
 ts INTEGER NOT NULL, request TEXT NOT NULL, meter TEXT,
 PRIMARY KEY(src,pos)
) WITHOUT ROWID, STRICT;
CREATE INDEX by_response ON copies(rid);
CREATE TABLE observations(
 src INTEGER NOT NULL, pos INTEGER NOT NULL, slot INTEGER NOT NULL, ts INTEGER NOT NULL,
 plan TEXT NOT NULL, minutes INTEGER NOT NULL, reset INTEGER NOT NULL,
 used REAL NOT NULL, account TEXT NOT NULL,
 PRIMARY KEY(src,pos,slot)
) WITHOUT ROWID, STRICT;
CREATE INDEX recent_readings ON observations(ts DESC,src,pos,slot);
-- One result per stable response, including rejected requests. Amounts are nanodollars.
CREATE TABLE entries(
 rid TEXT PRIMARY KEY, ts INTEGER NOT NULL, session TEXT NOT NULL,
 creator TEXT NOT NULL, account TEXT NOT NULL, period TEXT NOT NULL,
 model TEXT NOT NULL, tier TEXT NOT NULL, cost INTEGER,
 inp INTEGER NOT NULL, cache INTEGER NOT NULL, writes INTEGER NOT NULL,
 outp INTEGER NOT NULL, reasoning INTEGER NOT NULL, copies INTEGER NOT NULL,
 disputed INTEGER NOT NULL, owner_conflict INTEGER NOT NULL,
 price_conflict INTEGER NOT NULL, time_conflict INTEGER NOT NULL
) WITHOUT ROWID, STRICT;
CREATE INDEX chronological ON entries(ts,rid);
CREATE INDEX per_session ON entries(session,ts);
CREATE INDEX per_account ON entries(account,ts);
CREATE INDEX per_period ON entries(period,ts);
CREATE TABLE buckets(
 kind TEXT NOT NULL, name TEXT NOT NULL, calls INTEGER NOT NULL, inp INTEGER NOT NULL,
 cache INTEGER NOT NULL,writes INTEGER NOT NULL,outp INTEGER NOT NULL,reasoning INTEGER NOT NULL,
 cost INTEGER NOT NULL,unpriced INTEGER NOT NULL, mirrors INTEGER NOT NULL, disputed INTEGER NOT NULL,
 owner_conflict INTEGER NOT NULL,price_conflict INTEGER NOT NULL,time_conflict INTEGER NOT NULL,
 unassigned INTEGER NOT NULL, no_period INTEGER NOT NULL,
 PRIMARY KEY(kind,name)
) WITHOUT ROWID, STRICT;
PRAGMA application_id=1129137202;
PRAGMA user_version=2;
