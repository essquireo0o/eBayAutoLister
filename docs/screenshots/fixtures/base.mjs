// Shared invented data for docs/screenshots/capture.mjs. No real accounts, listings or sales.
export const icon=(label,c)=>'data:image/svg+xml;utf8,'+encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" width="400" height="300"><defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="${c}"/><stop offset="1" stop-color="#10262b"/></linearGradient></defs><rect width="400" height="300" fill="url(#g)"/><circle cx="200" cy="130" r="70" fill="#ffffff22"/><text x="200" y="146" font-family="Segoe UI" font-size="44" font-weight="700" fill="#fff" text-anchor="middle">${label}</text><text x="200" y="262" font-family="Segoe UI" font-size="20" fill="#ffffffaa" text-anchor="middle">sample photo</text></svg>`);
const items=[
 ['Canon AE-1 35mm Film Camera with 50mm f/1.8 Lens','CAM','#8a5a2b',189.99,3,'Film Cameras',14],
 ['Sony WH-1000XM4 Wireless Noise Canceling Headphones','AUDIO','#3b5b7a',179.5,5,'Headphones',9],
 ['Nintendo Game Boy Advance SP Silver AGS-101','GBA','#5d4a8a',129,2,'Video Game Consoles',22],
 ['DeWalt 20V MAX Cordless Drill Driver Kit DCD771','DRILL','#a0782a',94.95,6,'Power Tools',4],
 ['Vintage Pyrex Butterprint Mixing Bowl Set of 4','PYREX','#2b7a72',74,1,'Kitchenware',11],
 ['LEGO Star Wars Millennium Falcon 75257 Sealed','LEGO','#7a2f3b',154.99,4,'Building Toys',31],
 ['Apple iPad 9th Gen 64GB WiFi Space Gray','IPAD','#40525c',219,2,'Tablets',7],
 ['Keurig K-Classic Single Serve Coffee Maker','BREW','#6b4632',52.5,8,'Coffee Makers',2]];
export const listings=items.map((x,i)=>({offerId:'sample-'+i,listingId:'1000000000'+(10+i),sku:'DEMO-'+(101+i),title:x[0],thumbnailUrl:icon(x[1],x[2]),price:x[3],quantity:x[4],status:'PUBLISHED',category:x[5],categoryName:x[5],watchCount:x[6],lastModified:'2026-12-0'+(i+1)+'T15:00:00Z',updatedAt:'2026-12-0'+(i+1)+'T15:00:00Z'}));
const months=['Jan','Feb','Mar','Apr','May','Jun','Jul','Aug','Sep','Oct','Nov','Dec'].map((m,i)=>({label:m+' 26',month:`2026-${String(i+1).padStart(2,'0')}-01`,netProfit:[410,520,610,480,700,820,760,930,1010,880,1340,620][i],isCurrentMonth:i===11,sales:10+i}));
const flips=items.map((x,i)=>({id:i+1,soldUtc:`2026-12-${String(12-i).padStart(2,'0')}T12:00:00Z`,title:x[0],quantity:1,status:'paid',grossRevenue:x[3],fees:+(x[3]*0.133).toFixed(2),feesAreActual:true,costOfGoods:+(x[3]*0.4).toFixed(2),netProfit:+(x[3]*0.4).toFixed(2),roiPercent:100,source:'ebay'}));
const earnings={summary:{salesAllTime:214,salesThisMonth:9,unitsAllTime:231,netProfitThisMonth:620.4,netProfitLastMonth:1340.2,monthOverMonthPercent:12.4,netProfitAllTime:9080.55,netProfitLast30Days:1412.8,bestMonthLabel:'Nov 2026',bestMonthProfit:1340,averageProfitPerSale:42.43,averageRoiPercent:96.2,averageMarginPercent:38.4,grossRevenueAllTime:23650,costOfGoodsAllTime:9440,feesAllTime:3128,netProfitLastSomething:0},months,flips,best:[],returns:[],honesty:['Sample data for illustration only.']};
const dealC=(id,stage,title,qty,exp,real,risk,days,label)=>({stage,stageLabel:label,expectedProfit:exp,realizedProfit:real,capitalAtRisk:risk,daysInStage:days,flags:[],deal:{id,title,quantity:qty,sourceLabel:'Sample source'}});
const deals=[dealC(1,'sourced','KitchenAid Stand Mixer 5qt',1,88,null,0,2,'Sourced'),dealC(2,'bought','Vintage Seiko Automatic Watch',1,74,null,60,4,'Bought'),dealC(3,'bought','Herman Miller Aeron Size B',1,210,null,240,9,'Bought'),dealC(4,'listed','LEGO Millennium Falcon 75257',4,190,null,420,12,'Listed'),dealC(5,'listed','Sony WH-1000XM4 Headphones',2,96,null,210,6,'Listed'),dealC(6,'sold','Canon AE-1 Film Camera',1,70,82,0,3,'Sold')];
const stages=[['sourced','Sourced',1,0,88],['bought','Bought',2,300,284],['listed','Listed',2,630,286],['sold','Sold',1,108,0]].map(s=>({stage:s[0],label:s[1],count:s[2],capital:s[3],projectedProfit:s[4],realizedProfit:s[0]==='sold'?82:0}));
export const pipeline={summary:{capitalAtRisk:930,activeDeals:5,stalledCapital:300,projectedProfitInMotion:658,realizedProfit:2140,dealsClosed:31,forecastAccuracyPercent:104,gradedRealizedProfit:2140,gradedForecastProfit:2058,capitalDeployedAllTime:4820,realizedRevenue:7210,dealsProfitable:28,dealsAtALoss:3,medianDaysToCash:19,projectedProfitSourced:88,salesAwaitingCost:0},deals,stages,nextActions:[{urgency:'high',amountAtStake:240,label:'List it',title:'Herman Miller Aeron Size B',detail:'Bought 9 days ago and not listed yet.',stage:'bought',dealId:3}],honesty:['Sample data for illustration only.']};
const tax={hasSales:true,year:2026,availableYears:[2026,2025],yearInProgress:true,totalTax:2384.1,netProfit:9080.55,selfEmploymentTax:1283.1,incomeTax:1101,effectiveRatePercent:26,deductionsTotal:14570,taxSavedByDeductions:3820,assumptions:{incomeTaxRatePercent:12,deductionValuePercent:26.1},
 quarters:[['Q1','Jan – Mar','2026-04-15',410,41,1540],['Q2','Apr – May','2026-06-15',372,36,1180],['Q3','Jun – Aug','2026-09-15',640,62,2510],['Q4','Sep – Dec','2027-01-15',962,75,3850]].map((q,i)=>({name:q[0],covers:q[1],dueDate:q[2],setAside:q[3],sales:q[4],netProfit:q[5],isPast:i<3,isCurrent:i===3})),
 scheduleC:[['1','Gross receipts',23650],['4','Cost of goods sold',9440],['10','Commissions and fees',3128],['27a','Shipping and supplies',2002],['31','Net profit',9080.55]].map(l=>({line:l[0],label:l[1],amount:l[2],measured:l[0]!=='27a',basis:'From your recorded sales (sample data).',isSubtotal:l[0]==='31'})),
 form1099K:{expectedGross:23650,notes:['eBay reports gross payments, not profit. Keep your cost records.']},honesty:['Estimates to plan with, not tax advice.']};
const opt=(key,name,cost,delta,extra)=>({key,name,monthlyCost:cost,annualCost:cost*12,monthlyDelta:delta,basis:'Subscription plus insertion fees at 640 listings a month.',cheapestFrom:0,cheapestTo:250,unlocks:'Free listing allowance and lower final value fees.',...extra});
const storeplan={status:'ok',listingsPerMonth:640,currentPlanKey:'none',billingCycle:'annual',totalAnnualSaving:1418.4,headline:'A Basic Store would cost you less every month at your listing volume.',currentMonthlyCost:140,bestPlanName:'Basic Store',nextStep:'Switch on eBay’s Store subscription page.',detail:'Costed from 640 live listings.',billingMonthlySaving:0,honesty:['Rates are a sample; check eBay’s fee page.'],
 options:[opt('none','No Store',136.5,0,{isCurrent:true}),opt('starter','Starter',141.95,5.45,{neverCheapest:true}),opt('basic','Basic Store',21.95,-114.55,{isBest:true,cheapestFrom:120,cheapestTo:2100}),opt('premium','Premium Store',59.95,-76.55,{cheapestFrom:2101,cheapestTo:12000}),opt('anchor','Anchor Store',299.95,163.45,{cheapestFrom:12001,cheapestTo:null,annualBillingOnly:false})]};
const rs=(i,verdict,extra)=>{const x=items[i];return {title:x[0],verdict,profitPerMonth:[182,141,96,88,61,44,38,20][i],averageProfitPerUnit:+(x[3]*.38).toFixed(2),salesPerMonth:[2.6,2,1.4,2.3,1.1,1.6,.8,1.2][i],averageUnitCost:+(x[3]*.4).toFixed(2),roiPercent:95,activeListings:i%2?2:0,soldOut:!(i%2),unitsSold:9,sales:9,daysSinceLastSale:6+i*3,daysSinceSold:6+i*3,lastSoldDaysAgo:6+i*3,imageUrl:x[1]&&icon(x[1],x[2]),reason:'Sold repeatedly at a healthy margin.',...extra}};
const restock={status:'ok',stockStatus:'read',summary:{monthlyProfitOffTheShelf:340,soldOutLines:3,provenMonthlyProfit:612,rankedLines:5,cashToRestockSoldOut:418},restock:[rs(0,'restock'),rs(1,'restock'),rs(2,'restock'),rs(3,'restock'),rs(4,'restock')],stop:[rs(7,'stop',{profitPerMonth:-12})],needsCost:[],watch:[],honesty:['Sample data for illustration only.']};
const pp=(i,blocker,verdict,extra)=>{const x=items[i];return {title:x[0],imageUrl:icon(x[1],x[2]),blocker,verdict,rank:blocker==='price'?5:1,rivalsCounted:8,rivalsFound:8,basis:'delivered',myPrice:x[3],myComparedPrice:x[3]+8,targetRival:+(x[3]*.93).toFixed(2),medianRival:+(x[3]*.99).toFixed(2),premiumPercent:blocker==='price'?11.4:0,viewsKnown:true,viewCount:[212,148,388,97][i%4],watchCount:x[6],daysListed:12+i*7,hasCostBasis:true,netProfitNow:+(x[3]*.38).toFixed(2),itemPriceToLead:blocker==='price'?+(x[3]*.91).toFixed(2):null,headline:blocker==='price'?'Cheaper copies are ahead of you on delivered price.':'You are at the front of the shelf.',explanation:'',rivals:[],...extra}};
const position={status:'ok',itemsAnalyzed:8,summary:{capitalBehindTheShelf:1284,leading:4,visibilityBlocked:1,profitStillOnTheTable:356,pricedOut:3,worstPremiumPercent:18,worstPremiumTitle:items[1][0],cantWin:0},rows:[pp(1,'price','priced_out'),pp(5,'price','priced_out'),pp(2,'price','priced_out'),pp(3,'visibility','leading'),pp(0,'none','leading')],honesty:['Competing prices shown are invented sample data.']};
export const fx={
 '/api/setup/status':{hasAnthropicKey:true,hasBusinessPolicies:true,isReadyToList:true,ebaySandbox:false},
 '/api/setup/fields':{ebaySandbox:false,hasAnthropicKey:true,hasBusinessPolicies:true,hasEbayClientId:true,hasEbayClientSecret:true,defaultPostalCode:'00000',defaultCountry:'US',defaultHandlingTimeDays:1,defaultPackageType:'PACKAGE_THICK_ENVELOPE'},
 '/api/ebay/status':{hasToken:true,binding:{verified:true,ok:true}},
 '/api/ebay/token-status':{hasToken:true},
 '/api/ebay/listings':listings,
 '/api/ebay/policies':{fulfillmentPolicies:[{id:'1',name:'Sample shipping policy'}],paymentPolicies:[{id:'2',name:'Sample payment policy'}],returnPolicies:[{id:'3',name:'30 day returns'}]},
 '/api/local-listings/placeholder':listings,
 '/api/earnings':earnings,'/api/earnings/auto-status':{},
 '/api/deals':pipeline,'/api/tax':tax,'/api/store-plan':storeplan,'/api/store-plan/rates':{tiers:[],note:''},
 '/api/restock':restock,'/api/price-position':position,
 '/api/work/recoverable':[],'/api/update/check':{updateAvailable:false},
 '/api/license/status':{checked:true,valid:false},
 '/api/facebook/status':{connected:false},
};
const click=sel=>async p=>{await p.click(sel);await p.waitForTimeout(800)};
export const shots=[
 {name:'dashboard',url:'',act:async p=>{await p.evaluate(()=>{const h=[...document.querySelectorAll('h2,strong,p,div,span')].find(e=>e.textContent.trim()==='Get started');h?.closest('section,div[id]')?.remove()});await p.waitForTimeout(1500);await p.evaluate(()=>{scrollTo(0,0);document.querySelectorAll('*').forEach(e=>{if(e.scrollTop)e.scrollTop=0})});await p.waitForTimeout(1500)}},
 {name:'listings-table',url:'#listings',act:click('#btn-table-view')},
 {name:'money-made',url:'#earnings'},
 {name:'tax-pack',url:'#tax'},
 {name:'store-plan',url:'#storeplan'},
 {name:'restock-list',url:'#restock'},
 {name:'price-position',url:'#position'},
 {name:'deal-pipeline',url:'#pipeline'},
 {name:'settings',url:'#settings',act:async p=>{await p.evaluate(()=>{document.getElementById('settings-section').scrollIntoView({block:'start'})});await p.waitForTimeout(400)}},
];
