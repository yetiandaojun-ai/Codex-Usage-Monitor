-- One row per (response, duration), elected before any forecast sample limit.
-- The primary key yields newest-first scans by exact reset, with no sorting
-- or parsing of the original JSON payloads on the read path.
CREATE TABLE quota_evidence (
 plan TEXT NOT NULL, minutes INTEGER NOT NULL, reset INTEGER NOT NULL,
 request_ts INTEGER NOT NULL, rid TEXT NOT NULL, stamp INTEGER NOT NULL,
 tokens INTEGER NOT NULL, used REAL NOT NULL, owner TEXT NOT NULL,
 last_reset INTEGER NOT NULL, contested INTEGER NOT NULL,
 peer_minutes INTEGER NOT NULL, peer_reset INTEGER NOT NULL, peer_last INTEGER NOT NULL,
 peer_contested INTEGER NOT NULL,
 PRIMARY KEY(plan,minutes,reset,request_ts,rid)
) WITHOUT ROWID, STRICT;
CREATE UNIQUE INDEX evidence_by_request ON quota_evidence(rid,minutes);
CREATE INDEX evidence_by_owner ON quota_evidence(plan,minutes,reset,owner,request_ts) WHERE owner<>'';
CREATE INDEX evidence_by_disputed_end ON quota_evidence(plan,minutes,last_reset,request_ts) WHERE contested=1 AND reset<>last_reset;
CREATE INDEX observed_owner ON observations(plan,minutes,reset,account,ts) WHERE account<>'';
CREATE TABLE IF NOT EXISTS verified_quota(
 account TEXT NOT NULL,plan TEXT NOT NULL,minutes INTEGER NOT NULL,reset INTEGER NOT NULL,ts INTEGER NOT NULL,used REAL NOT NULL,
 PRIMARY KEY(account,minutes,ts)) WITHOUT ROWID,STRICT;
CREATE INDEX IF NOT EXISTS quota_reset ON verified_quota(minutes,reset,plan,ts);
PRAGMA user_version=3;
