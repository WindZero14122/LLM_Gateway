import json
import sqlite3
import tempfile
import unittest
from pathlib import Path
from layout import Layout, KIND, space, packed, digest


class Prototype(unittest.TestCase):
    def setUp(self):
        self.tmp=tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.a=self.device("a")
        self.b=self.device("b")
        self.s=space("https://sync.invalid/root","Synthetic A","vault-1")
        self.a.consent(self.s,True)
        self.p="provider-01"
        self.k="slot-01"
        self.seed(self.a)

    def device(self,n):
        db=sqlite3.connect(Path(self.tmp.name)/(n+".db"), isolation_level=None)
        self.addCleanup(db.close)
        db.executescript("""
          CREATE TABLE IF NOT EXISTS source_provider(id PRIMARY KEY,kind,endpoint,protocol,generation,enabled,strategy,primarykey,revision);
          CREATE TABLE IF NOT EXISTS source_slot(id PRIMARY KEY,provider,endpoint,protocol,generation,alias,protected_key,enabled,test);
          """)
        return Layout(db)

    def seed(self,x):
        x.db.execute("INSERT INTO source_provider VALUES(?,?,?,?,?,?,?,?,?)",(self.p,KIND,"https://vendor.invalid","Chat",1,0,9,self.k,77))
        x.db.execute("INSERT INTO source_slot VALUES(?,?,?,?,?,?,?,?,?)",(self.k,self.p,"https://vendor.invalid","Chat",1,"private alias","FAKE_SENTINEL_NOT_A_REAL_KEY",0,"private test"))

    def wire(self,alias="Slot A"):
        return self.a.project(self.s,self.p,self.k,alias,2,self.a.proof(self.p,self.k))

    def accept(self,x,raw):
        return x.accept(self.s,lambda:raw)

    def state(self,x):
        return x.state(self.s,self.p,self.k)

    def bind(self,x):
        x.bind_display(self.s,self.p,self.k,x.head(self.s),x.proof(self.p,self.k))

    def test_wire_whitelist_and_public_metadata(self):
        statements=[]
        self.a.db.set_trace_callback(statements.append)
        d=json.loads(self.wire()); self.assertEqual(d["changes"],[{"op":"put","provider":self.p,"slot":self.k,"alias":"Slot A","order":2}])
        self.assertFalse(any("protected_key" in q.lower() or "source_slot.*" in q.lower() for q in statements))
        self.assertTrue(all(value not in packed(d) for value in ["SENTINEL","vendor.invalid","private","Chat","Synthetic A","vault-1"]))
        self.assertEqual(len(d),5)

    def test_default_off_and_exact_scope(self):
        self.assertEqual(self.b.accept(self.s,lambda:self.fail("read while disabled")),"off")
        self.b.consent(self.s,True)
        for s in [space("https://sync.invalid/other","Synthetic A","vault-1"),space("https://sync.invalid/root","synthetic a","vault-1"),space("https://sync.invalid/root","Synthetic A","vault-2")]:
            self.assertFalse(self.b.enabled(s))
            self.b.consent(s,True)
            with self.assertRaisesRegex(ValueError,"scope"):
                self.b.accept(s,self.wire)
            self.assertIsNone(self.b.head(s))

    def test_new_device_no_guess_no_live_writes(self):
        self.b.consent(self.s,True); raw=self.wire(); self.accept(self.b,raw)
        self.assertEqual(self.state(self.b),"pending")
        with self.assertRaises(ValueError): self.bind(self.b)
        self.seed(self.b)
        before=list(self.b.db.execute("SELECT * FROM source_slot")),list(self.b.db.execute("SELECT * FROM source_provider"))
        self.assertEqual(self.state(self.b),"pending")
        self.bind(self.b); self.assertEqual(self.state(self.b),"display-only")
        drop=self.b.encode(self.s,[dict(op="drop",provider=self.p,slot=self.k)])
        self.accept(self.b,drop); self.assertEqual(self.state(self.b),"absent")
        self.assertEqual(before,(list(self.b.db.execute("SELECT * FROM source_slot")),list(self.b.db.execute("SELECT * FROM source_provider"))))
        self.accept(self.b,self.b.encode(self.s,json.loads(raw)["changes"]))
        self.assertEqual(self.state(self.b),"pending")

    def test_exact_ids_and_local_reuse(self):
        self.b.consent(self.s,True); self.accept(self.b,self.wire()); self.seed(self.b)
        self.b.db.execute("UPDATE source_slot SET id='different-slot',alias='Slot A'")
        with self.assertRaises(ValueError): self.bind(self.b)
        self.b.db.execute("UPDATE source_slot SET id=?",(self.k,)); self.bind(self.b)
        self.b.db.execute("UPDATE source_slot SET generation=generation+1")
        self.assertEqual(self.state(self.b),"suspended")
        self.assertEqual(self.state(self.device("b")),"suspended")

    def test_endpoint_kind_protocol_and_stale_choices(self):
        self.b.consent(self.s,True); self.accept(self.b,self.wire()); self.seed(self.b); self.bind(self.b)
        orig=self.b.proof(self.p,self.k); old=self.b.head(self.s)
        for sql,reset in [("UPDATE source_provider SET kind='OAuth'","UPDATE source_provider SET kind='"+KIND+"'"),
                          ("UPDATE source_provider SET endpoint='https://other.invalid'","UPDATE source_provider SET endpoint='https://vendor.invalid'"),
                          ("UPDATE source_slot SET protocol='Other'","UPDATE source_slot SET protocol='Chat'")]:
            self.b.db.execute(sql)
            self.assertEqual(self.state(self.b),"suspended")
            with self.assertRaises(ValueError): self.b.project(self.s,self.p,self.k,"Slot B",1,orig)
            self.b.db.execute(reset)
        self.accept(self.b,self.b.encode(self.s,[dict(op="drop",provider=self.p,slot="different-slot")]))
        with self.assertRaises(ValueError): self.b.bind_display(self.s,self.p,self.k,old,orig)

    def test_durable_atomic_recovery(self):
        self.b.consent(self.s,True); raw=self.wire()
        self.b.db.execute("CREATE TRIGGER failhead BEFORE UPDATE OF head ON scope BEGIN SELECT RAISE(ABORT,'synthetic rollback'); END")
        with self.assertRaises(sqlite3.DatabaseError):self.accept(self.b,raw)
        restarted=self.device("b"); self.assertIsNone(restarted.head(self.s)); self.assertEqual(self.state(restarted),"absent")
        restarted.db.execute("DROP TRIGGER failhead"); self.assertEqual(self.accept(restarted,raw),"applied")
        self.assertEqual(self.accept(self.device("b"),raw),"replay")
        with self.assertRaisesRegex(ValueError,"diverged"): self.accept(restarted,self.wire("Other"))
        self.assertEqual(restarted.head(self.s),digest(raw))

    def test_wire_errors_never_advance(self):
        self.b.consent(self.s,True); d=json.loads(self.wire())
        for m in [dict(d,version=2),dict(d,unexpected=1),dict(d,changes=d["changes"]*2),
                  dict(d,changes=[dict(d["changes"][0],secret="no")]),dict(d,changes=[dict(d["changes"][0],order=True)])]:
            with self.assertRaises(ValueError): self.accept(self.b,packed(m))
        with self.assertRaises(ValueError): self.accept(self.b,self.wire().replace('"version":1','"version":1,"version":1'))
        self.assertIsNone(self.b.head(self.s))

    def test_omission_reuse_disable_and_legacy_interleave(self):
        self.b.consent(self.s,True); raw=self.wire()
        objects={"vault/head":"v1"}; ext="extensions/provider-key-layout-v1/head"
        objects[ext]=raw; objects["vault/head"]="new old-client snapshot"
        self.accept(self.b,objects[ext])
        self.accept(self.b,self.b.encode(self.s,[dict(op="drop",provider=self.p,slot="other")]))
        self.assertEqual(self.state(self.b),"pending")
        h=self.b.head(self.s)
        with self.assertRaises(ValueError):
            self.accept(self.b,self.b.encode(self.s,[dict(op="drop",provider="wrong",slot=self.k)]))
        self.assertEqual(self.b.head(self.s),h)
        self.b.consent(self.s,False); self.assertEqual(self.state(self.b),"off")
        self.assertEqual(self.b.accept(self.s,lambda:self.fail()),"off")
        self.b.consent(self.s,True); self.assertEqual(self.state(self.b),"pending")


if __name__ == "__main__": unittest.main()
