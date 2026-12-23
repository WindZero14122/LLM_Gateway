"""Offline executable specification. No network, encryption, production adapter or Gateway import."""
import hashlib
import json
import re
import sqlite3
from contextlib import contextmanager

EXT = "provider-key-layout-v1"
KIND = "OpenAiCompatibleApiKey"
IDENT = re.compile(r"[a-zA-Z0-9_.-]{1,64}\Z")
HEX = re.compile(r"[0-9a-f]{64}\Z")
MAX = 262144


def packed(value):
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False, sort_keys=True)


def digest(value):
    return hashlib.sha256(value.encode()).hexdigest()


def space(address, account, vault):
    # Caller's exact canonical address/account/verified vault ID; never normalize or infer here.
    if not all(isinstance(v, str) and v and not v.isspace() for v in (address, account, vault)):
        raise ValueError("incomplete scope")
    return digest(packed([address, account, vault]))


def parse(raw):
    def unique(items):
        d = dict(items)
        if len(d) != len(items):
            raise ValueError("duplicate property")
        return d
    if not isinstance(raw, str) or len(raw.encode()) > MAX:
        raise ValueError("size")
    d = json.loads(raw, object_pairs_hook=unique)
    if not isinstance(d, dict) or set(d) != {"extension","version","parent","scope","changes"}:
        raise ValueError("envelope")
    if d["extension"] != EXT or type(d["version"]) != int or d["version"] != 1:
        raise ValueError("version")
    if not HEX.fullmatch(d["scope"]) or not (d["parent"] is None or HEX.fullmatch(d["parent"])):
        raise ValueError("ancestry")
    rows = d["changes"]
    if type(rows) != list or not 0 < len(rows) <= 256:
        raise ValueError("count")
    seen = set()
    for row in rows:
        keys = {"op","provider","slot"}
        if not isinstance(row, dict) or row.get("op") not in ("put","drop"):
            raise ValueError("operation")
        if row["op"] == "put":
            keys |= {"alias","order"}
        if set(row) != keys or any(not isinstance(row[k], str) or not IDENT.fullmatch(row[k]) for k in ("provider","slot")):
            raise ValueError("fields")
        if row["slot"] in seen:
            raise ValueError("duplicate slot")
        seen.add(row["slot"])
        if row["op"] == "put":
            a, n = row["alias"], row["order"]
            if type(a) != str or not 1 <= len(a) <= 64 or a.strip() != a or not a.isprintable():
                raise ValueError("alias")
            if type(n) != int or not 0 <= n <= 65535:
                raise ValueError("order")
    return d


@contextmanager
def write(db):
    db.execute("BEGIN IMMEDIATE")
    try:
        yield
        db.commit()
    except BaseException:
        db.rollback()
        raise


class Layout:
    """Only for newly-created synthetic SQLite databases. Does not accept filesystem paths."""

    def __init__(self, db):
        self.db = db
        db.executescript("""
          CREATE TABLE IF NOT EXISTS scope(id TEXT PRIMARY KEY, enabled INTEGER NOT NULL DEFAULT 0, head TEXT);
          CREATE TABLE IF NOT EXISTS template(space TEXT, provider TEXT, slot TEXT, alias TEXT, ord INTEGER,
              deleted INTEGER NOT NULL, localproof TEXT, PRIMARY KEY(space,slot));
          """)

    def enabled(self,s):
        return self.db.execute("SELECT 1 FROM scope WHERE id=? AND enabled=1",(s,)).fetchone() is not None

    def consent(self,s,on):
        with write(self.db):
            self.db.execute("INSERT INTO scope(id,enabled) VALUES(?,?) ON CONFLICT(id) DO UPDATE SET enabled=excluded.enabled",(s,int(on)))

    def head(self,s):
        row = self.db.execute("SELECT head FROM scope WHERE id=?",(s,)).fetchone()
        return row[0] if row else None

    def proof(self,p,k):
        # Synthetic view supplies a durable local incarnation: not a secret or a cross-device identity.
        # Never select Alias, ProtectedApiKey, primary, strategy, diagnostics, flags or OAuth.
        row = self.db.execute("""SELECT p.kind,p.endpoint,p.protocol,c.endpoint,c.protocol,c.generation,p.generation
            FROM source_provider p JOIN source_slot c ON c.provider=p.id WHERE p.id=? AND c.id=?""",(p,k)).fetchone()
        if not row or row[0] != KIND or not row[1] or not row[2] or row[1:3] != row[3:5]:
            return None
        return digest(packed([p,k,*row]))

    def project(self,s,p,k,alias,order,expected):
        # Public display metadata supplied deliberately by user; never copy arbitrary credential text.
        if not self.enabled(s) or not expected or expected != self.proof(p,k):
            raise ValueError("unverified identity")
        return self.encode(s,[dict(op="put",provider=p,slot=k,alias=alias,order=order)])

    def encode(self,s,ops):
        if not self.enabled(s):
            raise ValueError("disabled")
        raw = packed(dict(extension=EXT,version=1,parent=self.head(s),scope=s,changes=ops))
        parse(raw)
        return raw

    def accept(self,s,load):
        # Untrusted wire after decryption; caller would provide immutable envelope and CAS receipt.
        # One transaction: deltas and local accepted head never split. Missing objects aren't deletions.
        with write(self.db):
            if not self.enabled(s):
                return "off"
            raw = load()
            d = parse(raw)
            if d["scope"] != s:
                raise ValueError("scope")
            h, old = digest(raw), self.head(s)
            if h == old:
                return "replay"
            if d["parent"] != old:
                raise ValueError("diverged: require explicit version-bound resolution")
            for row in d["changes"]:
                p,k = row["provider"],row["slot"]
                prev = self.db.execute("SELECT provider FROM template WHERE space=? AND slot=?",(s,k)).fetchone()
                if prev and prev[0] != p:
                    raise ValueError("reused slot")
                drop = row["op"] == "drop"
                self.db.execute("""INSERT INTO template VALUES(?,?,?,?,?,?,NULL)
                    ON CONFLICT(space,slot) DO UPDATE SET alias=excluded.alias,ord=excluded.ord,deleted=excluded.deleted,
                    localproof=CASE WHEN excluded.deleted=1 THEN NULL ELSE template.localproof END""",
                    (s,p,k,row.get("alias"),row.get("order"),int(drop)))
            self.db.execute("UPDATE scope SET head=? WHERE id=?",(h,s))
            return "applied"

    def bind_display(self,s,p,k,head,expected):
        with write(self.db):
            if not self.enabled(s) or not head or head != self.head(s) or not expected or self.proof(p,k) != expected:
                raise ValueError("stale or unknown decision")
            changed=self.db.execute("""UPDATE template SET localproof=? WHERE space=? AND provider=? AND slot=? AND deleted=0""",
                                    (expected,s,p,k)).rowcount
            if changed != 1:
                raise ValueError("absent")

    def state(self,s,p,k):
        if not self.enabled(s):
            return "off"
        row=self.db.execute("SELECT deleted,localproof FROM template WHERE space=? AND provider=? AND slot=?",(s,p,k)).fetchone()
        if not row or row[0]:
            return "absent"
        if not row[1]:
            return "pending"
        return "display-only" if row[1] == self.proof(p,k) else "suspended"
