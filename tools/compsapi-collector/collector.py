#!/usr/bin/env python3
"""Quota-reserved, resumable sold-price collection. No credentials in logs/state."""
from __future__ import annotations
import argparse,concurrent.futures,datetime as dt,decimal,fcntl,gzip,json,math,os,pathlib,shutil,signal,sqlite3,threading,time,urllib.error,urllib.parse,urllib.request,uuid

UTC=dt.timezone.utc
API='https://api.compsapi.com/v1/'
CONDITIONS={'used':'Pre-Owned','new':'Brand New','open_box':'Open Box','refurbished':'Refurbished','parts':'Parts Only'}
STOP=threading.Event()
def stamp():return dt.datetime.now(UTC).isoformat()
def log(event,**fields):print(json.dumps({'at':stamp(),'event':event,**fields},separators=(',',':')),flush=True)
def connect(path):
 c=sqlite3.connect(path.as_uri()+'?mode=rw',uri=True,timeout=30);c.row_factory=sqlite3.Row;c.execute('pragma busy_timeout=30000');return c
def number(value):
 if value is None or isinstance(value,bool):return None
 try:
  n=decimal.Decimal(str(value));return float(n) if n.is_finite() and n>=0 else None
 except decimal.InvalidOperation:return None
def normalize(item,job,now):
 ident=str(item.get('item_id') or '').strip();title=str(item.get('title') or '').strip();price=number(item.get('price'))
 if not ident.isdigit() or len(ident)>32 or not title or price is None:return None,'invalid_identity_title_or_price'
 if item.get('completed') is False:return None,'cancelled_or_incomplete'
 if str(item.get('currency','USD')).upper()!='USD':return None,'non_usd'
 sold=item.get('last_sold')
 if not sold:return None,'missing_sold_date'
 try:
  when=dt.datetime.fromisoformat(str(sold).replace('Z','+00:00'))
  if when.tzinfo is None:when=when.replace(tzinfo=UTC)
  if when.timestamp()>time.time()+86400:return None,'future_sold_date'
  sold=when.astimezone(UTC).isoformat()
 except (ValueError,TypeError,OverflowError):return None,'invalid_sold_date'
 seller=item.get('seller');seller=seller.get('username','') if isinstance(seller,dict) else seller
 image=item.get('image') or item.get('image_url');image=image[0] if isinstance(image,list) and image else image
 values=(ident,title[:2000],price,number(item.get('shipping_cost')),CONDITIONS[job['condition']],str(seller or '')[:300],sold,job['category'],None,None,'https://www.ebay.com/itm/'+ident,str(image or '')[:3000],job['query'],now,json.dumps(item,separators=(',',':'),ensure_ascii=False))
 return values,None

def initialize(master,state):
 with master:
  master.execute('''create table if not exists CompsApiPages(
   Id text primary key, CollectedAt text not null, JobId integer not null, Query text not null,
   ConditionFilter text not null, StartDate text not null, EndDate text not null, Page integer not null,
   ReturnedRows integer not null, InsertedRows integer not null, RejectedRows integer not null,
   ResponseGzip blob not null)''')
  master.execute('create index if not exists ix_compsapi_pages_collected on CompsApiPages(CollectedAt)')
  for action in ['delete','update']:
   master.execute(f"create trigger if not exists compsapi_pages_no_{action} before {action} on CompsApiPages begin select raise(abort,'CompsAPI history is append-only');end")
 with state:
  state.executescript('''create table if not exists jobs(
   id integer primary key,category text not null,query text not null,condition text not null,
   start text not null,end text not null,page integer not null default 1,status text not null default 'pending',
   priority integer not null default 0,attempts integer not null default 0,available_at real not null default 0,
   last_page_at real not null default 0,oldest_day text,note text,
   unique(query,condition,start,end));
   create index if not exists ix_jobs_schedule on jobs(status,available_at,priority,id);
   create table if not exists meta(key text primary key,value text not null);
   create table if not exists metrics(key text primary key,value integer not null);
   create table if not exists pending_pages(job_id integer primary key,job_json text not null,payload_gzip blob not null);
   create table if not exists category_turns(category text primary key,turn integer not null,dispatches integer not null default 0);
   ''')
  state.execute("update jobs set status='pending' where status='running'")
def enqueue(c,category,query,condition,start,end,priority=0):
 if start>end:return
 c.execute('insert or ignore into jobs(category,query,condition,start,end,priority) values(?,?,?,?,?,?)',(category,query,condition,start.isoformat(),end.isoformat(),priority))
def seed(c,path):
 groups=json.loads(path.read_text(encoding='utf-8'));lists={k:[q.strip() for q in v.split('|') if q.strip()] for k,v in groups.items()}
 terms=[(cat,terms[i]) for i in range(max(map(len,lists.values()))) for cat,terms in lists.items() if i<len(terms)]
 today=dt.datetime.now(UTC).date();start=today-dt.timedelta(days=29)
 # Idempotent initial window; a service restart never re-seeds finished work.
 last=c.execute("select value from meta where key='seeded_day'").fetchone()
 if last:return # One finite backfill; never re-seed completed categories automatically.
 with c:
  for condition in CONDITIONS:
   for category,query in terms:enqueue(c,category,query,condition,start,today)
  c.execute("insert into meta values('seeded_day',?) on conflict(key) do update set value=excluded.value",(today.isoformat(),))
 log('seeded',keywords=len(terms),categories=len(lists),jobs=len(terms)*len(CONDITIONS))
def metric(c,key,value):c.execute('insert into metrics values(?,?) on conflict(key) do update set value=value+excluded.value',(key,value))

PLANNED='claude_plan'
def select_job(state,now):
 """Finish available miner backfill, then rotate other unfinished categories."""
 eligible="status='pending' and available_at<=? and id not in(select job_id from pending_pages)"
 categories=[r[0] for r in state.execute('select distinct category from jobs where '+eligible,(now,))]
 if not categories:return None
 others=[category for category in categories if category not in('mining',PLANNED)]
 # Owner 2026-12-27: the recursive bot's comps planner (BackgroundBots/comps_planner.py) picks the searches
 # Claude judges most valuable for appraisals; those jobs run before everything else.
 if PLANNED in categories:category=PLANNED
 elif 'mining' in categories:category='mining'
 else:
  turns={r['category']:r['turn'] for r in state.execute('select category,turn from category_turns')}
  category=min(others or categories,key=lambda name:(turns.get(name,0),name))
 return state.execute('select * from jobs where '+eligible+' and category=? order by priority,id limit 1',(now,category)).fetchone()

def record_dispatch(state,category):
 saved=state.execute("select value from meta where key='dispatch_turn'").fetchone();turn=(int(saved[0]) if saved else 0)+1
 state.execute("insert into meta values('dispatch_turn',?) on conflict(key) do update set value=excluded.value",(str(turn),))
 state.execute('insert into category_turns values(?,?,1) on conflict(category) do update set turn=excluded.turn,dispatches=dispatches+1',(category,turn))

class Gate:
 def __init__(self,rpm=90):self.rpm=rpm;self.lock=threading.Lock();self.next=0.
 def wait(self):
  with self.lock:now=time.monotonic();due=max(now,self.next);self.next=due+60/max(1,self.rpm)
  time.sleep(max(0,due-time.monotonic()))
def fetch(endpoint,params,key,gate):
 gate.wait();url=API+endpoint+('?' + urllib.parse.urlencode(params) if params else '')
 request=urllib.request.Request(url,headers={'Authorization':'Bearer '+key,'User-Agent':'ING-Sold-Collector/1.0','Accept':'application/json'})
 try:
  with urllib.request.urlopen(request,timeout=90) as response:
   body=response.read(24*1024*1024+1)
   if len(body)>24*1024*1024:return 0,{'error':'response_too_large'},60
   try:return response.status,json.loads(body),0
   except (ValueError,UnicodeDecodeError):return 0,{'error':'invalid_json'},60
 except urllib.error.HTTPError as e:
  try:retry=min(3600,max(10,int(e.headers.get('Retry-After','60'))))
  except ValueError:retry=60
  return e.code,{},retry
 except (OSError,urllib.error.URLError,TimeoutError):return 0,{},60
def usage_budget(payload,fraction):
 quota=payload.get('monthly_quota');used=payload.get('monthly_used')
 if quota is None:quota=payload.get('daily_cap');used=payload.get('used');period='daily'
 else:period='monthly'
 if not isinstance(quota,(int,float)) or not isinstance(used,(int,float)) or quota<=0 or used<0:raise ValueError('quota unavailable')
 return {'quota':int(quota),'used':int(used),'cap':math.floor(quota*fraction),'period':period,'rpm':int(payload.get('rpm_limit') or 10),'plan':str(payload.get('plan','unknown'))}
def ingest(master,job,payload):
 items=payload.get('items');assert isinstance(items,list),'invalid items'
 now=stamp();values=[];rejected=0;oldest=None
 for item in items:
  if not isinstance(item,dict):rejected+=1;continue
  value,error=normalize(item,job,now)
  if value:
   values.append(value);day=value[6][:10];oldest=day if oldest is None else min(day,oldest)
  else:rejected+=1
 # The full original provider page is retained, including rejected/cancelled rows.
 raw=gzip.compress(json.dumps(payload,separators=(',',':'),ensure_ascii=False).encode(),compresslevel=3)
 with master:
  cursor=master.executemany('''insert into SoldListings(ItemId,Title,Price,Shipping,Condition,Seller,SoldDate,Category,Brand,Model,ItemUrl,ImageUrl,SearchKeyword,DateCollected,RawJson)
   values(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?) on conflict(ItemId) do nothing''',values)
  inserted=max(0,cursor.rowcount)
  master.execute('insert into CompsApiPages values(?,?,?,?,?,?,?,?,?,?,?,?)',(str(uuid.uuid4()),now,job['id'],job['query'],job['condition'],job['start'],job['end'],job['page'],len(items),inserted,rejected,raw))
 return len(items),inserted,rejected,oldest
def finish_job(state,job,payload,oldest,page_limit):
 start=dt.date.fromisoformat(job['start']);end=dt.date.fromisoformat(job['end']);today=dt.datetime.now(UTC).date();earliest=today-dt.timedelta(days=1094)
 has_next=payload.get('next_page') is True
 if has_next and job['page']<page_limit:
   state.execute("update jobs set status='pending',page=page+1,priority=-1,attempts=0,last_page_at=?,oldest_day=coalesce(?,oldest_day) where id=?",(time.time(),oldest,job['id']))
 elif has_next and start<end:
   mid=start+(end-start)//2
   enqueue(state,job['category'],job['query'],job['condition'],max(start,earliest),mid,0)
   enqueue(state,job['category'],job['query'],job['condition'],max(mid+dt.timedelta(days=1),earliest),end,0)
   state.execute("update jobs set status='done',note='split_at_page_limit' where id=?",(job['id'],))
 else:
   state.execute("update jobs set status=?,note=? where id=?",('capped' if has_next else 'done','single_day_page_limit' if has_next else None,job['id']))
   # Preserve breadth first; older monthly windows have lower scheduling priority.
   older_end=start-dt.timedelta(days=1);older_start=max(earliest,older_end-dt.timedelta(days=29))
   enqueue(state,job['category'],job['query'],job['condition'],older_start,older_end,10)

def run(args):
 key=pathlib.Path(args.credential).read_text().strip()
 if not key:raise SystemExit('Credential unavailable')
 args.state.parent.mkdir(parents=True,exist_ok=True)
 lock=(args.state.parent/'collector.lock').open('a');fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
 state=sqlite3.connect(args.state,timeout=30);state.row_factory=sqlite3.Row
 master=connect(args.database);initialize(master,state);seed(state,args.seeds)
 signal.signal(signal.SIGTERM,lambda *_:STOP.set());signal.signal(signal.SIGINT,lambda *_:STOP.set())
 baseline=master.execute('select count(*) from SoldListings').fetchone()[0];added=0;last_count=time.monotonic();gate=Gate(90);budget=None;checked=0.;spent=0;blocked=0.;requests_this_run=0;futures={};next_status=0.;last_seed=time.monotonic()
 def save_page(job,payload):
  returned,inserted,rejected,oldest=ingest(master,job,payload)
  with state:
   finish_job(state,job,payload,oldest,args.page_limit)
   state.execute('delete from pending_pages where job_id=?',(job['id'],))
   for k,v in [('successful_requests',1),('returned_rows',returned),('inserted_unique',inserted),('duplicates',returned-rejected-inserted),('rejected_rows',rejected)]:metric(state,k,v)
  log('page_saved',category=job['category'],query=job['query'],condition=job['condition'],page=job['page'],returned=returned,inserted=inserted,total_estimate=baseline+added+inserted)
  return inserted
 def status(reason='running'):
  counts=dict(state.execute('select key,value from metrics'));jobs=dict(state.execute('select status,count(*) from jobs group by status'))
  mining=dict(state.execute("select status,count(*) from jobs where category='mining' group by status"))
  active=mining.get('pending',0)+mining.get('running',0);gaps=sum(mining.get(k,0) for k in ['capped','rejected','expired'])
  result={'updated':stamp(),'state':reason,'target':args.target,'database':str(args.database),'estimated_total':baseline+added,'rows_added_this_run':added,'workers':args.workers,'quota_fraction':args.quota_fraction,'budget':budget,'jobs':jobs,'metrics':counts,'category_dispatches':dict(state.execute('select category,dispatches from category_turns')),'scheduling':'Finish available miner history first, then rotate unfinished other categories; no automatic repeat','mining_jobs':mining,'mining_backfill_state':'in_progress' if active else 'exhausted_with_gaps' if gaps else 'complete','disk_free_bytes':shutil.disk_usage(args.database.parent).free}
  tmp=args.state.parent/'status.json.new';tmp.write_text(json.dumps(result,indent=2));tmp.replace(args.state.parent/'status.json')
 with concurrent.futures.ThreadPoolExecutor(max_workers=args.workers) as pool:
  while True:
   now=time.monotonic()
   pending=state.execute('select job_json,payload_gzip from pending_pages limit 1').fetchone()
   if pending and now>=blocked:
    try:added+=save_page(json.loads(pending[0]),json.loads(gzip.decompress(pending[1])))
    except (sqlite3.Error,AssertionError):blocked=now+60;log('pending_page_waiting_for_database')
   for future in list(futures):
    if not future.done():continue
    job=futures.pop(future)
    try:code,payload,retry=future.result()
    except Exception:code,payload,retry=0,{},60
    if code==200 and isinstance(payload,dict) and payload.get('ok') is not False and isinstance(payload.get('items'),list) and isinstance(payload.get('next_page'),bool):
     spent+=max(1,int(payload.get('requests_counted',1)))
     with state:state.execute('insert or replace into pending_pages values(?,?,?)',(job['id'],json.dumps(job),gzip.compress(json.dumps(payload).encode(),compresslevel=3)))
     try:added+=save_page(job,payload)
     except (sqlite3.Error,AssertionError):
      with state:state.execute("update jobs set status='running',note='durable_page_waiting_for_database' where id=?",(job['id'],))
      log('database_retry',job=job['id']);blocked=max(blocked,now+60);continue
    else:
     with state:state.execute("update jobs set status='pending',attempts=attempts+1,available_at=?,note=? where id=?",(time.time()+max(30,retry),'http_'+str(code),job['id']));metric(state,'failed_requests',1)
     if code in (401,403):log('authentication_paused',http=code);STOP.set()
     elif code in (402,429):blocked=max(blocked,now+max(60,retry));checked=0
     elif code==400:
      # A stale pagination cursor can be safely replayed; unique ItemIds prevent duplication.
      with state:state.execute("update jobs set page=1,last_page_at=0,available_at=?,status=?,note='request_reset_or_rejected' where id=?",(time.time()+120,'pending' if job['page']>1 else 'rejected',job['id']))
     else:blocked=max(blocked,now+max(30,retry))
     log('request_delayed',http=code,job=job['id'])
   if args.max_requests and requests_this_run>=args.max_requests and not futures and not state.execute('select 1 from pending_pages limit 1').fetchone():status('bounded_run_complete');break
   if STOP.is_set():
    if not futures:status('stopped');break
    time.sleep(.2);continue
   if now-last_count>600 and not futures:
    baseline=master.execute('select count(*) from SoldListings').fetchone()[0];added=0;last_count=now
   if now-last_seed>3600:seed(state,args.seeds);last_seed=now
   if baseline+added>=args.target:
    if futures:time.sleep(.2);continue
    actual=master.execute('select count(*) from SoldListings').fetchone()[0]
    if actual>=args.target:status('target_reached');log('target_reached',rows=actual);break
    baseline=actual;added=0
   free=shutil.disk_usage(args.database.parent).free
   if free<args.reserve_gib*1024**3:
    status('disk_reserve_pause');log('disk_reserve_pause',free=free)
    if args.max_requests:break
    STOP.wait(60);continue
   if now<blocked:status('provider_backoff');STOP.wait(min(5,blocked-now));continue
   # Recheck account-wide consumption, including searches outside this collector.
   near=budget and budget['cap']-budget['used']-spent<100
   if budget is None or now-checked>(5 if near else 30):
    code,payload,_=fetch('usage',{},key,gate);checked=time.monotonic()
    if code!=200 or not isinstance(payload,dict):status('quota_check_unavailable');STOP.wait(10);continue
    try:budget=usage_budget(payload,args.quota_fraction)
    except ValueError:status('quota_check_unavailable');STOP.wait(30);continue
    spent=0;gate.rpm=max(1,min(args.max_rpm,math.floor(budget['rpm']*args.quota_fraction)))
    args.page_limit=min(200,{'free':10,'starter':25}.get(budget['plan'].lower(),200))
   if budget['used']+spent+len(futures)>=budget['cap']:
    status('twenty_percent_reserved')
    if args.max_requests and not futures:break
    if not futures:STOP.wait(60)
    else:time.sleep(.2)
    continue
   if now>next_status:status();next_status=now+10
   while len(futures)<args.workers and budget['used']+spent+len(futures)<budget['cap'] and (not args.max_requests or requests_this_run<args.max_requests):
    job=select_job(state,time.time())
    if job is None:break
    job=dict(job);today=dt.datetime.now(UTC).date();earliest=today-dt.timedelta(days=1094)
    if dt.date.fromisoformat(job['end'])<earliest:
     with state:state.execute("update jobs set status='expired' where id=?",(job['id'],))
     continue
    if job['page']>1 and time.time()-job['last_page_at']>3.5*3600:
     with state:state.execute('update jobs set page=1 where id=?',(job['id'],))
     job['page']=1
    with state:
     state.execute("update jobs set status='running' where id=?",(job['id'],))
     record_dispatch(state,job['category'])
    params={'q':job['query'],'condition':job['condition'],'site':'US','size':240,'best_offer':1,'completed':1,'start':str(max(earliest,dt.date.fromisoformat(job['start']))),'end':job['end'],'page':job['page']}
    futures[pool.submit(fetch,'sold',params,key,gate)]=job;requests_this_run+=1
   if not futures:
    status('waiting_for_jobs');STOP.wait(10)
   else:time.sleep(.15)
 master.close();state.close();lock.close()

if __name__=='__main__':
 p=argparse.ArgumentParser();p.add_argument('--database',type=pathlib.Path,default=pathlib.Path('/srv/ing-marketplace/Marketplace.db'));p.add_argument('--state',type=pathlib.Path,default=pathlib.Path('/srv/ing-compsapi/collector.db'));p.add_argument('--seeds',type=pathlib.Path,default=pathlib.Path(__file__).with_name('seeds.json'));p.add_argument('--credential',default=os.path.join(os.environ.get('CREDENTIALS_DIRECTORY','/run/credentials/ing-compsapi-collector.service'),'compsapi-key'));p.add_argument('--target',type=int,default=75000000);p.add_argument('--workers',type=int,default=3);p.add_argument('--quota-fraction',type=float,default=.8);p.add_argument('--max-rpm',type=int,default=96);p.add_argument('--page-limit',type=int,default=200);p.add_argument('--reserve-gib',type=float,default=12);p.add_argument('--max-requests',type=int,default=0);args=p.parse_args()
 if not 0<args.quota_fraction<=.8 or not 1<=args.workers<=4:p.error('Reserve at least 20 percent; use one to four workers')
 run(args)
