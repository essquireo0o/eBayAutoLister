import datetime as dt,gzip,json,pathlib,sqlite3,tempfile,time,unittest
import collector as c
from unittest.mock import patch
from types import SimpleNamespace

class Tests(unittest.TestCase):
 def setUp(self):
  self.tmp=tempfile.TemporaryDirectory();p=pathlib.Path(self.tmp.name);self.master=sqlite3.connect(p/'master.db');self.master.row_factory=sqlite3.Row
  self.master.execute('create table SoldListings(Id integer primary key,ItemId text unique,Title text not null,Price real,Shipping real,Condition text,Seller text,SoldDate text,Category text,Brand text,Model text,ItemUrl text,ImageUrl text,SearchKeyword text,DateCollected text,RawJson text)')
  self.state=sqlite3.connect(p/'state.db');self.state.row_factory=sqlite3.Row;c.initialize(self.master,self.state)
  self.job={'id':1,'category':'coins','query':'Morgan dollar','condition':'used','start':'2026-11-01','end':'2026-11-30','page':1}
  self.item={'item_id':'123456789012','title':'Morgan silver dollar','price':32.5,'last_sold':'2026-11-20T16:30:00Z','shipping_cost':None,'completed':True}
 def tearDown(self):self.master.close();self.state.close();self.tmp.cleanup()
 def test_quota_reserves_twenty_percent(self):
  b=c.usage_budget({'monthly_quota':300000,'monthly_used':123,'rpm_limit':120},.8);self.assertEqual(b['cap'],240000);self.assertEqual(b['used'],123)
  with self.assertRaises(ValueError):c.usage_budget({},.8)
 def test_duplicate_and_original_pages_retained(self):
  payload={'ok':True,'items':[self.item],'next_page':False}
  self.assertEqual(c.ingest(self.master,self.job,payload)[:3],(1,1,0));self.assertEqual(c.ingest(self.master,self.job,payload)[:3],(1,0,0))
  self.assertEqual(self.master.execute('select count(*) from SoldListings').fetchone()[0],1)
  self.assertEqual(self.master.execute('select count(*) from CompsApiPages').fetchone()[0],2)
  raw=self.master.execute('select ResponseGzip from CompsApiPages limit 1').fetchone()[0];self.assertEqual(json.loads(gzip.decompress(raw)),payload)
  with self.assertRaises(sqlite3.IntegrityError):self.master.execute('delete from CompsApiPages')
 def test_cancelled_and_bad_prices_retained_only_in_page(self):
  items=[{**self.item,'completed':False},{**self.item,'price':'NaN'},{**self.item,'price':-1},{**self.item,'item_id':'not-id'}]
  self.assertEqual(c.ingest(self.master,self.job,{'items':items})[:3],(4,0,4))
 def test_unknown_shipping_is_not_zero(self):
  row,reason=c.normalize(self.item,self.job,c.stamp());self.assertIsNone(reason);self.assertIsNone(row[3]);self.assertEqual(row[4],'Pre-Owned')
 def test_pagination_checkpoint_and_split(self):
  with self.state:
   self.state.execute('insert into jobs(id,category,query,condition,start,end,page) values(1,?,?,?,?,?,?)',('coins','Morgan dollar','used','2026-11-01','2026-11-30',1))
   c.finish_job(self.state,self.job,{'next_page':True},'2026-11-20',200)
  self.assertEqual(self.state.execute('select page from jobs where id=1').fetchone()[0],2)
  job={**self.job,'page':200}
  with self.state:c.finish_job(self.state,job,{'next_page':True},'2026-11-01',200)
  children=self.state.execute('select start,end from jobs where id!=1 order by start').fetchall();self.assertEqual(len(children),2)
  self.assertEqual(children[0]['end'],'2026-11-15');self.assertEqual(children[1]['start'],'2026-11-16')
 def test_single_day_saturation_reported(self):
  job={**self.job,'start':'2026-11-20','end':'2026-11-20','page':200}
  with self.state:
   self.state.execute('insert into jobs(id,category,query,condition,start,end,page) values(1,?,?,?,?,?,?)',('coins','Morgan dollar','used',job['start'],job['end'],200));c.finish_job(self.state,job,{'next_page':True},job['start'],200)
  self.assertEqual(self.state.execute('select status from jobs where id=1').fetchone()[0],'capped')
 def test_seed_idempotent(self):
  p=pathlib.Path(self.tmp.name)/'seeds.json';p.write_text(json.dumps({'coins':'coin|Morgan dollar','antiques':'antique'}))
  c.seed(self.state,p);first=self.state.execute('select count(*) from jobs').fetchone()[0];c.seed(self.state,p)
  self.assertEqual(first,15);self.assertEqual(self.state.execute('select count(*) from jobs').fetchone()[0],first)
 def test_crash_after_import_replays_without_duplicate(self):
  payload={'items':[self.item],'next_page':True};job=self.job
  with self.state:
   self.state.execute('insert into jobs(id,category,query,condition,start,end,page,status) values(1,?,?,?,?,?,?,?)',('coins',job['query'],'used',job['start'],job['end'],1,'running'))
   self.state.execute('insert into pending_pages values(?,?,?)',(1,json.dumps(job),gzip.compress(json.dumps(payload).encode())))
  c.ingest(self.master,job,payload) # Process stops before queue checkpoint.
  c.initialize(self.master,self.state)
  saved=self.state.execute('select * from pending_pages').fetchone();restored=json.loads(gzip.decompress(saved['payload_gzip']))
  self.assertEqual(c.ingest(self.master,job,restored)[1],0)
  with self.state:c.finish_job(self.state,job,restored,'2026-11-20',200);self.state.execute('delete from pending_pages where job_id=1')
  self.assertEqual(self.master.execute('select count(*) from SoldListings').fetchone()[0],1)
  self.assertEqual(self.state.execute('select page from jobs where id=1').fetchone()[0],2)
 def test_no_sold_request_after_eighty_percent(self):
  p=pathlib.Path(self.tmp.name);(p/'key').write_text('unit-test-placeholder');(p/'seeds').write_text(json.dumps({'coins':'coin'}))
  args=SimpleNamespace(credential=str(p/'key'),state=p/'state2.db',database=p/'master.db',seeds=p/'seeds',target=75000000,workers=3,quota_fraction=.8,max_rpm=96,page_limit=200,reserve_gib=0,max_requests=3)
  def fake(endpoint,*_):
   self.assertEqual(endpoint,'usage');return 200,{'monthly_quota':300000,'monthly_used':240000,'rpm_limit':120,'plan':'business'},0
  with patch.object(c,'fetch',side_effect=fake):c.run(args)
  self.assertEqual(json.loads((p/'status.json').read_text())['state'],'twenty_percent_reserved')
 def test_finish_miners_then_move_to_broad_categories(self):
  with self.state:
   for category in ['antiques','coins','tools','mining']:
    self.state.execute('insert into jobs(category,query,condition,start,end,priority) values(?,?,?,?,?,?)',(category,category,'used','2026-11-01','2026-11-30',-1 if category=='coins' else 0))
  picked=[]
  for _ in range(3):
   row=c.select_job(self.state,time.time());picked.append(row['category'])
   with self.state:c.record_dispatch(self.state,row['category'])
  self.assertEqual(picked,['mining']*3)
  with self.state:self.state.execute("update jobs set status='done' where category='mining'")
  picked=[]
  for _ in range(6):
   row=c.select_job(self.state,time.time());picked.append(row['category'])
   with self.state:c.record_dispatch(self.state,row['category'])
  self.assertEqual(picked,['antiques','coins','tools']*2)
 def test_claude_plan_jobs_run_before_miners_and_categories(self):
  with self.state:
   for category in ['coins','mining',c.PLANNED]:
    self.state.execute('insert into jobs(category,query,condition,start,end) values(?,?,?,?,?)',(category,category,'used','2026-11-01','2026-11-30'))
  self.assertEqual(c.select_job(self.state,time.time())['category'],c.PLANNED)
  with self.state:self.state.execute("update jobs set status='done' where category=?",(c.PLANNED,))
  self.assertEqual(c.select_job(self.state,time.time())['category'],'mining')
 def test_completed_categories_not_reseeded_next_day(self):
  p=pathlib.Path(self.tmp.name)/'seeds.json';p.write_text(json.dumps({'mining':'Antminer','coins':'coin'}));c.seed(self.state,p)
  with self.state:self.state.execute("update meta set value='2026-01-01' where key='seeded_day'");self.state.execute("update jobs set status='done'")
  count=self.state.execute('select count(*) from jobs').fetchone()[0];c.seed(self.state,p)
  self.assertEqual(self.state.execute('select count(*) from jobs').fetchone()[0],count)
  self.assertIsNone(c.select_job(self.state,time.time()))
 def test_unavailable_miners_do_not_stall_other_categories(self):
  with self.state:
   for cat in ['mining','coins']:
    self.state.execute('insert into jobs(category,query,condition,start,end,available_at) values(?,?,?,?,?,?)',(cat,cat,'used','2026-11-01','2026-11-30',time.time()+1000 if cat=='mining' else 0))
  self.assertEqual(c.select_job(self.state,time.time())['category'],'coins')

if __name__=='__main__':unittest.main()
