// Sourcing and research screens. Every product, price and place here is invented.
import {listings,fx,icon,shots as baseShots} from './base.mjs';
const L=listings, img=i=>L[i].thumbnailUrl;
const base=(i,extra)=>({listingId:L[i].listingId,sku:L[i].sku,title:L[i].title,imageUrl:img(i),url:'#',quantity:1,listPrice:L[i].price,marketPrice:+(L[i].price*.94).toFixed(2),marketComparable:true,soldCompCount:14+i,terapeakCompCount:0,costBasis:+(L[i].price*.4).toFixed(2),watchCount:L[i].watchCount,daysListed:20+i*9,...extra});
fx['/api/offers/watchers']={status:'ok',eligibilityChecked:true,itemsAnalyzed:6,activeListings:8,summary:{totalWatchers:91,listingsWithWatchers:8,readyToSend:5,watchersReachable:78,averageDiscountPercent:9.2,revenueIfOneEachAccepts:712,netIfOneEachAccepts:301,marginGivenUpIfAllAccept:72,blockedByFloor:1,notEligible:0},
 items:[5,2,0,4,1].map(i=>base(i,{verdict:'ready',canSend:true,discountPercent:10,offerPrice:+(L[i].price*.9).toFixed(2),buyerPays:+(L[i].price*.9).toFixed(2),netProfit:+(L[i].price*.3).toFixed(2),netAtOffer:+(L[i].price*.3).toFixed(2),netProfitAtOffer:+(L[i].price*.3).toFixed(2),verdictNote:'Still above your floor.',signals:[]}))};
const steps=p=>[0,7,14,21].map((d,k)=>({daysFromNow:d,onUtc:`2026-12-${16+d>31?31:16+d}T12:00:00Z`,price:+(p*(1-.07*(k+1))).toFixed(2),percentOffListPrice:7*(k+1),netProfit:+(p*(.3-.07*(k+1))+ 6).toFixed(2),note:['First nudge','Meet the market','Undercut the shelf','Break-even floor'][k],isFloor:k===3}));
fx['/api/inventory/rescue']={status:'ok',staleAfterDays:60,summary:{},bundles:[],plans:[3,7,4].map((i,k)=>base(i,{hasPlan:true,urgency:['act_now','soon','watch'][k],daysListed:140-k*25,capitalTiedUp:+(L[i].price*.4*L[i].quantity).toFixed(2),headline:'A dated ladder that stops at your break-even.',why:'It has been live far longer than similar items take to sell.',steps:steps(L[i].price),signals:['Few views in the last 30 days','Priced above recent sold median']}))};
fx['/api/relist/recover']={status:'ok',lookbackDays:45,summary:{askedAndUnsold:486,analyzed:5,cashSunk:194,withCostBasis:5,readyToRelist:4,relistValue:442,netIfAllSell:168,secondChanceBidders:3,secondChanceValue:214,underwater:1,alreadyRelisted:0,endedListings:5},
 items:[0,1,3,4].map((i,k)=>base(i,{canRelist:true,verdict:['second_chance','relist_cheaper','relist_as_is','relist_cheaper'][k],verdictNote:'Priced against recent sold comps.',daysSinceEnded:4+k*6,hitCount:88+k*31,bidCount:k===0?3:0,endPrice:L[i].price,relistPrice:+(L[i].price*(k===2?1:.91)).toFixed(2),samePrice:k===2,relistChangePercent:-9,netProfitAtRelist:+(L[i].price*.31).toFixed(2),netProfitAtEndPrice:+(L[i].price*.38).toFixed(2),signals:[],bidders:[]}))};
fx['/api/promoted/board']={status:'ok',itemsAnalyzed:6,activeListings:8,comparedRatePercent:8,summary:{adFeePerRoundAtCurrent:86.4,adFeePerRoundAtRecommended:54.2,overspendPerRound:41.7,overPromoted:3,shouldNotPromote:1,netGainPer100:1240,underPromoted:2,extraProfitPerMonth:118,withSalesHistory:5,advised:6,listingsAnalyzed:6,withCostBasis:6,blendedRecommendedPercent:5.3},
 items:[0,1,2,5,6,7].map((i,k)=>base(i,{verdict:['over_promoted','under_promoted','on_target','over_promoted','under_promoted','dont_promote'][k],needsChange:k!==2,price:L[i].price,categoryLabel:L[i].category,quantitySold:4+k,netPerSale:+(L[i].price*.3).toFixed(2),netProfit:+(L[i].price*.3).toFixed(2),netBeforeAds:+(L[i].price*.3).toFixed(2),categoryAverageRatePercent:6.5,categoryRatePercent:6.5,currentRatePercent:8,recommendedRatePercent:[5,9,8,4,10,0][k],adFeeAtRecommended:+(L[i].price*.05).toFixed(2),breakEvenLiftAtRecommendedPercent:18,modeledLiftAtRecommendedPercent:26,verdictNote:'Sized against this listing\u2019s own margin.'}))};
const svc=(name,carrier,cost,extra)=>({eligible:true,name,carrier,note:'Priced from your ZIP across all zones.',expectedCost:cost,extraVsBest:cost-9.8,nearestZoneCost:cost-2,farthestZoneCost:cost+5,billableWeightOz:56,transitDaysMin:2,transitDaysMax:5,...extra});
const mode=(mode,name,rec,p,ship)=>({mode,name,recommended:rec,description:'Same total to the buyer.',verdict:rec?'Least exposed to distant buyers.':'Works, with more zone risk.',itemPrice:p,buyerPaidShipping:ship,netExpected:41.2,zoneRisk:4.6,netNear:43.5,netFar:37.1,underwaterBuyerPercent:0,buyerOutlayNear:p+8,buyerOutlayFar:p+14});
fx['/api/shipping/quote']={status:'ok',headline:'USPS Ground Advantage is the cheapest way to send this: about $9.80',note:'Calibrated estimates, not live carrier quotes.',shippingLoadPercent:11,package:{source:'estimated',weightLb:3.4,lengthIn:14,widthIn:11,heightIn:5,volumeCubicIn:770,basis:'Estimated from the title.'},best:{billableWeightOz:56},modes:[mode('flat','Flat shipping',true,79.99,9.99),mode('free','Free shipping',false,89.98,0),mode('calculated','Calculated shipping',false,79.99,0)],
 services:[svc('Ground Advantage','USPS',9.8,{recommended:true,extraVsBest:0}),svc('Priority Mail','USPS',13.4),svc('UPS Ground','UPS',14.9),svc('FedEx Home Delivery','FedEx',15.6)],tips:[],zoneMix:[]};
fx['/api/copilot/scan']={scannedListings:8,listingsNeedingWork:5,categoryUnknown:0,policies:{total:3,shipping:[{currentName:'Flat:USPS Ground(Free),1 business day (copy 2)',proposedName:'Free Shipping - 1 Day Handling'},{currentName:'Calculated:USPS Priority Mail',proposedName:'Calculated Priority - 1 Day Handling'}],payment:[{currentName:'eBay Payments (1)',proposedName:'Immediate Payment'}],returns:[]},
 listings:[{title:L[3].title,issues:[{code:'category_catchall',summary:'Filed in a catch-all category'}]},{title:L[4].title,issues:[{code:'category_missing',summary:'Secondary category missing'},{code:'title_short',summary:'Title uses 48 of 80 characters'}]},{title:L[7].title,issues:[{code:'title_short',summary:'Title uses 41 of 80 characters'},{code:'specifics_empty',summary:'6 item specifics are empty'}]}]};
const watch=(id,q,p,n)=>({id,enabled:true,query:q,categoryLabel:'',zipCode:'00000',radiusMiles:40,sources:'craigslist,ebay',minNetProfit:p,minRoiPercent:30,maxAsk:0,maxDistanceMiles:0,requireConfidentEvidence:true,lastStatus:'ok',lastMatchCount:n,lastRunUtc:new Date(Date.now()-36e5).toISOString(),lastNote:n+' cleared your bar.',nextRunUtc:new Date(Date.now()+72e5).toISOString(),totalAlertCount:n+4,totalProfitFound:n*120,name:q});
fx['/api/radar/status']={settings:{enabled:true,quietHoursEnabled:true,quietStartHour:22,quietEndHour:7},watches:[watch(1,'dewalt drill kit',35,2),watch(2,'canon film camera',40,1)],unreadCount:2,scanning:false};
fx['/api/radar/alerts']=[[3,'dewalt drill kit',45,95,32,'DRILL'],[0,'canon film camera',60,190,88,'CAM']].map((a,k)=>({id:k+1,read:false,headline:L[a[0]].title,title:L[a[0]].title,watchName:a[1],sourceLabel:'Sample classifieds',location:'Sampletown',foundUtc:new Date(Date.now()-(k+1)*5e6).toISOString(),compCount:21,localAsk:a[2],resalePrice:a[3],netProfit:a[4],roiPercent:a[4]/a[2]*100,maxBuyPrice:a[2]+a[4]-20,daysToCash:11,imageUrl:img(a[0]),url:'#',evidenceNote:'Priced against 21 sold comps.'}));
fx['/api/snap']={call:'buy',callLabel:'BUY',reason:'It resells well above the ask, with plenty of recent sales behind the price.',pricedAs:'Nintendo Game Boy Advance SP AGS-101',item:'Game Boy Advance SP',imageUrl:img(2),sourceLabel:'Typed by you',categoryLabel:'Video Game Consoles',elapsedMs:2100,payUpTo:78,profitAtPayUpTo:24,askWasKnown:true,askPrice:55,netProfit:47.2,roiPercent:86,resalePrice:129,quickSalePrice:112,buyMax:102.2,daysToCash:9,speedLabel:'sells fast',evidenceTier:'confident',evidenceNote:'38 sold comps in the last 90 days.',compCount:38,warnings:['Check the screen for dead pixels before you pay.'],soldSearchUrl:'#'};
const sn=(i,v,now,max,profit,h,opt)=>({itemId:'s'+i,title:L[i].title,imageUrl:img(i),url:'#',verdict:v,soldCompCount:18,terapeakCompCount:0,speedTier:'fast',risks:[],endUtc:new Date(Date.now()+h*36e5).toISOString(),timeTier:h<1?'urgent':'soon',buyingOption:opt||'AUCTION',bidCount:4,currentPrice:now,price:now,shippingCost:8,totalNow:now+8,resalePrice:L[i].price,marketPrice:L[i].price,maxBid:max,netAtMaxBid:profit,profitAtMaxBid:profit,netProfitAtMaxBid:profit,bidHeadroom:max-now,snipeAtUtc:new Date(Date.now()+h*36e5-8000).toISOString(),discountPercent:Math.round((1-now/L[i].price)*100),verdictNote:'Still priced well under recent sales.'});
fx['/api/snipes']={status:'ok',priceIsRealHours:6,termsWereTyped:true,terms:[{term:'canon ae-1',reason:'typed',priced:true,kept:6},{term:'game boy sp',reason:'typed',priced:true,kept:5}],honesty:['The app never places a bid for you.'],summary:{snipeCount:3,profitAtCeilings:118,bestProfit:52,capitalToWinAll:236,closingWithinTheHour:1,tooEarlyCount:2,listingsScanned:24,termsScanned:2,listingsRejected:7},candidates:[sn(0,'snipe',61,112,52,.7),sn(2,'snipe',38,72,34,2.4),sn(5,'watch',92,98,32,5)]};
const li=(description,qty,retail,resale,net,share)=>({description,quantity:qty,unitRetail:retail,unitResale:resale,resalePrice:resale,resaleEach:resale,sellableUnits:qty*.8,netRecovery:net,costShare:net*.45,allocatedCost:net*.45,netProfit:net*.55,valueSharePercent:share,carriesTheValue:share>10,status:'priced',soldCompCount:22,terapeakCompCount:0,evidenceNote:'22 sold comps',confidenceLevel:'Good'});
fx['/api/lots/analyze']={status:'ok',verdict:'buy',verdictNote:'At this ask the lot clears your target return with room to spare.',linesExtracted:7,linesPriced:7,productsPriced:7,coveragePercent:100,maxBid:1090,breakEvenAsk:1526,targetRoiPercent:40,sourceNote:'Sample manifest',warnings:[],
 totals:{totalCost:800,netProfit:726,roiPercent:90.8,marginPercent:38,grossResale:1890,sellableUnits:64,manifestUnits:80,estimatedFees:251,estimatedShipCost:113,netRecovery:1526,costPerSellableUnit:12.5,manifestRetailTotal:4021,resalePercentOfRetail:47,daysToSellSlowestLine:74,medianDaysToSell:21},assumptions:{sellableRatePercent:80,label:'Customer returns',priceFactorPercent:90},
 concentration:{linesForEightyPercent:4},items:[li('Sony WH-1000XM4 Headphones',2,348,179,262,27),li('DeWalt DCD771C2 Drill Kit',4,169,95,281,24),li('Anker PowerCore 10000',20,26,17,205,17),li('Ninja BL610 Blender',6,90,48,196,13),li('Instant Pot Duo 6qt',5,100,52,180,9)]};
const tr=(i,p,v,sig)=>({product:L[i].title,nicheLabel:L[i].category,resaleSource:'Sold comps',soldCompCount:40,terapeakCompCount:0,confidenceLevel:'Good',verdict:v,verdictNote:'Selling for more, and more often, than the window before.',maxBuyPrice:+(L[i].price*.55).toFixed(2),maxToPay:+(L[i].price*.55).toFixed(2),buyUnder:+(L[i].price*.45).toFixed(2),upsideIfHolds:+(L[i].price*p/100).toFixed(2),upsidePerUnit:+(L[i].price*p/100).toFixed(2),currentPrice:L[i].price,recentSales:24,priorSales:16,trend:{isRising:true,signal:sig,reliability:'solid',priceChangePercent:p,relativeVelocityChangePercent:p*1.5,projectedPrice:+(L[i].price*(1+p/100)).toFixed(2),slopePerMonth:4.2,currentMedianPrice:L[i].price,recentMedian:L[i].price,priorMedian:L[i].price/(1+p/100),recentCount:24,priorCount:16,note:'Two windows of sold history compared.',points:[1,2,3,4,5,6].map(k=>({price:L[i].price*(.85+k*.03),medianPrice:L[i].price*(.85+k*.03),sales:10+k,count:10+k}))}});
fx['/api/trends/radar']={status:'ok',rows:[tr(2,18.4,'buy_now','surging'),tr(0,11.2,'buy_now','rising'),tr(5,7.5,'watch','rising'),tr(4,4.1,'watch','rising')],summary:{analyzed:42,rising:4,buyNow:2,productsMeasured:42,risingCount:4},nextSeed:2,corpus:{}};
const pick=(i,pay,net,d)=>({id:'p'+i,title:L[i].title,imageUrl:img(i),sourceLabel:'Sample classifieds',buyPrice:pay,cost:pay,netProfit:net,roiPercent:net/pay*100,daysToCash:d,spentSoFar:pay,profitSoFar:net,cumulativeSpend:pay,cumulativeProfit:net,quantity:1,compCount:18,url:'#'});
fx['/api/sourcing/budget']={status:'ok',eligibleCount:9,leftOut:[],alternatives:[],plan:{headline:'Three smaller deals beat the single biggest one.',objectiveLabel:'most profit',picks:[pick(2,60,54,9),pick(3,45,38,14),pick(0,80,71,12),pick(1,90,66,8),pick(6,140,62,6)],capitalDeployed:415,leftover:85,totalNetProfit:291,blendedRoiPercent:70,allCashBackBy:'Dec 30',firstCashBackBy:'Dec 22',weightedDaysToCash:10,capitalTurnsPerYear:36,profitPerDay:20.8,annualizedRoiPercent:1800,unknownSpeedCount:0}};
fx['/api/photos/library']=[{modelKey:'Canon AE-1',imageCount:4,photos:['/sample-photos/CAM-front.jpg','/sample-photos/CAM-back.jpg','/sample-photos/CAM-top.jpg','/sample-photos/CAM-lens.jpg']},{modelKey:'Game Boy Advance SP',imageCount:3,photos:['/sample-photos/GBA-front.jpg','/sample-photos/GBA-open.jpg','/sample-photos/GBA-back.jpg']},{modelKey:'DeWalt DCD771',imageCount:2,photos:['/sample-photos/DRILL-kit.jpg','/sample-photos/DRILL-side.jpg']}];

Object.assign(fx['/api/inventory/rescue'],{activeListings:8,itemsAnalyzed:8,summary:{trappedCapital:612,staleListings:3,oldestDaysListed:140,medianDaysListed:115,stepsDueNow:3,plansReady:3,cashIfEveryPlanClears:486,profitGivenUpIfEveryPlanClears:74,bundlesFound:1,capitalFreedByBundles:120,incrementalNetFromBundles:38}});
fx['/api/inventory/rescue'].plans.forEach((p,k)=>p.urgency=['critical','high','watch'][k]);
fx['/api/promoted/board'].items.forEach(it=>Object.assign(it,{netPerSaleNoAds:+(it.price*.3).toFixed(2),marginPercent:30,categoryCompetition:'typical',maxSustainableRatePercent:22,adFeeAtCurrent:+(it.price*.08).toFixed(2),adFeeAtRecommended:+(it.price*it.recommendedRatePercent/100).toFixed(2),adFeeChangePerSale:1,note:it.verdictNote,signals:[],ladder:[]}));
fx['/api/snipes'].candidates.forEach(c=>Object.assign(c,{expectedSale:c.resalePrice,pricedAs:c.title.split(' ').slice(0,4).join(' '),condition:'Used',sellerUsername:'sample_seller',sellerFeedbackScore:250,confidenceLevel:'Good confidence',shippingStated:true,daysToCash:11}));
fx['/api/sourcing/budget'].plan.picks.forEach((p,i)=>Object.assign(p,{rank:i+1,spend:p.buyPrice,why:'Strong return for the cash, with a measured selling speed.',speedTier:'fast',cumulativeSpend:[60,105,185,275,415][i],cumulativeProfit:[54,92,163,229,291][i]}));
fx['/api/radar/status'].watches.forEach(w=>w.intervalMinutes=180);
Object.assign(fx['/api/trends/radar'],{compsScanned:12400,buyNowCount:2,totalTrendHeadroom:45,windowDays:45,productsRising:4,productsMeasured:42,corpus:{isReadable:true,datedComps:3120,datedCoveragePercent:92,newestCompAgeDays:2}});
const play=(i,profit,buy,tier,d)=>({tier,product:L[i].title,searchQuery:L[i].title,nicheLabel:L[i].category,imageUrl:img(i),netProfit:profit,bestBuyPrice:buy,maxBuyPrice:buy+profit,targetBuyPrice:buy,ebayExpectedSale:L[i].price,roiPercent:profit/buy*100,daysToCash:d,speedTier:'fast',profitPerDay:profit/d,soldCompCount:38,confidenceLevel:'Good confidence',liquidityLevel:'Sells steadily',estimatedMonthlySales:24,tierNote:'Real margin and real demand.',whereToLook:'Check eBay Buy It Now and local classifieds.',sources:[{source:'ebay',sourceLabel:'eBay',title:L[i].title,url:'#',buyPrice:buy,netProfit:profit,location:'Sample seller'}],canWatch:true});
fx['/api/opportunities/roll-the-dice']={status:'ok',seed:1,nextSeed:2,jackpotCount:1,count:3,fastCashCount:2,totalPotentialProfit:168,compsScanned:12400,productsConsidered:36,productsPriced:14,productsSourced:8,productsDropped:5,supplyRejected:3,ebaySupplySearched:true,sources:[],rollsToCoverEverything:6,nichesInUniverse:24,niches:[{label:'Film cameras',playsFound:1,probes:['canon ae-1']},{label:'Handheld consoles',playsFound:1,probes:['game boy sp']},{label:'Power tools',playsFound:1,probes:['dewalt drill']}],plays:[play(0,71,80,'jackpot',9),play(2,54,45,'good',12),play(3,31,40,'good',18)]};

fx['/api/sourcing/budget'].plan.picks.forEach(p=>Object.assign(p,{totalNetProfit:p.netProfit,profitPerDay:p.netProfit/p.daysToCash}));
fx['/api/trends/radar'].rows.forEach((r,k)=>{Object.assign(r,{ebayExpectedSale:r.currentPrice,ebayMedian:r.currentPrice,maxBuyToday:r.maxBuyPrice,targetBuyPrice:r.buyUnder,profitAtTarget:+(r.currentPrice*.3).toFixed(2),marginAtTargetPercent:30,trendHeadroom:r.upsidePerUnit,searchQuery:r.product,daysToCash:12,speedTier:'fast',profitPerDay:2.4});Object.assign(r.trend,{prior:{soldCount:16,medianPrice:r.currentPrice*.9},recent:{soldCount:24,medianPrice:r.currentPrice},series:[7,6,5,4,3,2,1,0].map((w,i)=>({weeksAgo:w,soldCount:4+i,medianPrice:+(r.currentPrice*(.84+i*.025+((i+k)%3)*.012)).toFixed(2)}))})});
for(const k of ['high-sell-through','low-competition','pricing-recommendations'])fx['/api/insights/'+k]={items:[]};
fx['/api/insights/seasonal-demand']={current:{monthName:'December',categories:[],items:[]},upcoming:{monthName:'January',categories:[],items:[]}};
const click=(sel,ms=1500)=>async p=>{await p.click(sel);await p.waitForTimeout(ms)};
const scrollTo=sel=>async p=>{await p.evaluate(s=>document.querySelector(s)?.scrollIntoView({block:'start'}),sel)};
const src = (id, label, count, extra = {}) => ({ id, label, status: 'ok', count, searchUrl: '', scopeLabel: '', ...extra });

const row = (i, source, sourceLabel, title, ask, sale, comps, days, miles, place, posted, verdict, note, open, ship = 12) => {
  const fees = Math.round((sale * 0.1325 + 0.3 + ship) * 100) / 100;
  const net = Math.round((sale - fees - ask) * 100) / 100;
  return {
    source, sourceLabel, itemId: 'demo' + i, title, url: '#', imageUrl: icon(title.split(' ')[0].toUpperCase(), ['#8a5a2b', '#40525c', '#3b5b7a', '#7a2f3b', '#5d4a8a'][i]),
    localAsk: ask, buyCostAllIn: ask, location: place, distanceMiles: miles, postedAgo: posted, categoryId: 'anything',
    ebayExpectedSale: sale, ebayResaleMedian: sale, resaleSource: 'sold', soldCompCount: comps, pricedCompCount: comps,
    evidenceTier: 'confident', confidenceLevel: 'High confidence', liquidityLevel: 'High liquidity', identityVerified: true,
    daysToCash: days, profitPerDay: net / days, speedTier: days <= 21 ? 'fast' : 'steady',
    estimatedFees: fees, netProfit: net, roiPercent: (net / ask) * 100, marginPercent: (net / sale) * 100,
    maxBuyPrice: Math.floor(sale - fees - 100), verdict, verdictNote: note,
    negotiation: { verdict: 'negotiate', headline: 'Room to open lower', askPrice: ask, openingOffer: open, targetPrice: open + 10, walkAwayPrice: ask },
  };
};
const items = [
  row(0, 'craigslist', 'Craigslist', 'Canon AE-1 camera with three lenses and flash', 60, 249, 42, 9, 9, 'Springfield', '3h ago', 'goldmine', 'Bundle sells for far more than the ask.', 45, 14),
  row(1, 'facebook', 'Facebook Marketplace', 'Herman Miller Aeron office chair size B', 180, 525, 64, 16, 6, 'Riverton', '5h ago', 'goldmine', 'Deep sold history at this size.', 140, 68),
  row(2, 'craigslist', 'Craigslist', 'Sony WH-1000XM4 headphones with case', 45, 189, 96, 5, 18, 'Lakeside', '1d ago', 'goldmine', 'Fast mover, easy to ship.', 35, 9),
  row(3, 'facebook', 'Facebook Marketplace', 'KitchenAid Artisan stand mixer 5 qt', 90, 265, 58, 12, 11, 'Fairview', '2h ago', 'solid', 'Steady seller; test the motor.', 70, 24),
  row(4, 'craigslist', 'Craigslist', 'Nintendo Switch OLED with dock and games', 110, 275, 210, 6, 14, 'Maple Hills', '8h ago', 'solid', 'Very liquid.', 95, 15),
];

const venue = (venueKey, venueLabel, saleModeLabel, verdict, price, costs, o) => {
  const net = price == null ? null : Math.round((price - costs.reduce((a, c) => a + c.amount, 0)) * 100) / 100;
  return {
    venue: venueKey, venueLabel, saleModeLabel, verdict, expectedPrice: price, costs, netProceeds: net,
    netProfit: net == null ? null : net - 60, netVsEbay: null, buyerPaidShipping: 0, confidenceLevel: 'High confidence',
    createUrl: '#', ...o,
  };
};
const cost = (label, amount) => ({ key: label, label, amount, detail: 'Sample estimate' });
const venues = [
  venue('facebook', 'Facebook Marketplace', 'Local pickup, cash on handoff', 'best', 171, [], { evidenceKind: 'asking', sampleCount: 11, daysToCash: null, speedLabel: 'Depends on local buyers', priceBasis: 'Median nearby ask $190, marked down 10%.', feeNote: 'Local pickup pays no selling fee.' }),
  venue('ebay', 'eBay', 'Shipped to the buyer', 'lower', 189.99, [cost('Final value fee', 25.47), cost('Shipping label', 14.2), cost('Packaging', 1.5)], { evidenceKind: 'sold', sampleCount: 42, daysToCash: 9, netPerDay: 9.87, priceBasis: '42 sold comps in the last 90 days.', feeNote: 'Sample eBay fee profile.' }),
  venue('craigslist', 'Craigslist', 'Local pickup, cash on handoff', 'lower', 144, [], { evidenceKind: 'asking', sampleCount: 6, daysToCash: null, speedLabel: 'Depends on local buyers', priceBasis: 'Median nearby ask $160, marked down 10%.', feeNote: 'No fee on a private-party sale.' }),
  venue('mercari', 'Mercari', 'Shipped to the buyer', 'no_data', null, [], { evidenceKind: 'none', sampleCount: 0, priceToBeatEbay: 178.5, note: 'No price data. Only the price needed to match eBay is shown.', feeNote: 'Estimated seller fee.' }),
];
venues.forEach(v => { if (v.venue !== 'ebay' && v.netProceeds != null) v.netVsEbay = Math.round((v.netProceeds - venues[1].netProceeds) * 100) / 100; });

Object.assign(fx, {
  '/api/local/arbitrage': {
    status: 'ok', query: 'weekend finds', zipCode: '00000', radiusMiles: 40, items, count: items.length,
    sources: [src('craigslist', 'Craigslist', 23, { analyzed: 23, ranked: 3, profitableCount: 3, potentialProfit: 560 }),
      src('facebook', 'Facebook Marketplace', 14, { analyzed: 14, ranked: 2, profitableCount: 2, potentialProfit: 350 })],
    localListingsFound: 37, productsPriced: 19, goldmineCount: 3, fastCashCount: 5,
    totalPotentialProfit: items.reduce((a, r) => a + r.netProfit, 0), categories: [], couponStores: [],
    soldCompsConfigured: true,
  },
  '/api/where-to-sell': {
    status: 'ok', verdict: 'move', hasCostBasis: true, zipCode: '00000', radiusMiles: 40,
    headline: 'Sell it on Facebook Marketplace: you keep more of the price',
    subhead: 'No selling fee and no shipping label on a local pickup.',
    extraVsEbay: venues[0].netVsEbay, warnings: [], venues,
  },
});

const source = (id, label) => ({ id, label, available: true, locationBased: true, requiresConnection: false, note: '', manualSites: [] });
fx['/api/local/sources'] = [source('craigslist', 'Craigslist'), source('facebook', 'Facebook Marketplace')];
fx['/api/local/categories'] = [{ id: 'anything', label: 'Anything', group: 'General' }];
fx['/api/facebook/browse-options'] = { categories: [], sorts: [], conditions: [], dates: [], delivery: [], radii: [20, 40, 60] };

export const shots=[
 ...baseShots,
 {name:'offers-to-watchers',url:'#offers',act:click('#wo-scan-btn')},
 {name:'rescue-aging-stock',url:'#rescue',act:click('#rsc-scan-btn')},
 {name:'lost-sales-relist',url:'#relist',act:click('#rl-scan-btn')},
 {name:'ad-rate-advisor',url:'#promoted',act:click('#ad-scan-btn')},
 {name:'ship-smart',url:'#shipping',act:async p=>{await p.fill('#ship-title','Vintage film camera with lens');await click('#ship-quote-btn')(p)}},
 {name:'listing-copilot',url:'#copilot',act:click('#copilot-scan-btn')},
 {name:'deal-radar',url:'#radar'},
 {name:'snap-and-source',url:'#snap',act:async p=>{
   // Capture-only: the app caps .snap-body at 780px, so on a wide window its grey stops short and leaves a
   // white strip. Carry the same colour across rather than cropping or restyling the screen.
   await p.evaluate(()=>{const sec=document.getElementById('snap-section');sec.style.background=getComputedStyle(sec.querySelector('.snap-body')).backgroundColor;});await p.fill('#snap-what','Game Boy Advance SP');await p.fill('#snap-ask','55');await click('#snap-run-btn')(p)}},
 {name:'auction-sniper',url:'#snipe',act:click('#sn-scan-btn')},
 {name:'lot-analyzer',url:'#lots',act:async p=>{await p.evaluate(()=>{const t=document.querySelector('#lots-section textarea');t.value='Description,Qty,Unit Retail\nSony WH-1000XM4 Headphones,2,348';t.dispatchEvent(new Event('input',{bubbles:true}))});await p.fill('#lot-ask','800');await click('#lot-analyze-btn')(p);await scrollTo('#lot-verdict')(p)}},
 {name:'rising-now',url:'#trends',act:async p=>{await click('#tr-scan-btn')(p)}},
 {name:'spend-my-budget',url:'#budget',act:click('#bud-plan-btn')},
 {name:'photo-library',url:'#photos'},
 {name:'opportunity-finder',url:'#opportunity',act:async p=>{await click('#dice-roll-btn',2000)(p);await p.uncheck('#dice-min-100');await scrollTo('#dice-results')(p)}},
 {name:'local-deals',url:'#opportunity',act:async p=>{
   await p.fill('#fb-query-input','weekend finds');await p.fill('#fb-zip-input','00000');await click('#fb-arb-btn')(p);
   await scrollTo('#fb-arb-results')(p)}},
 {name:'where-to-sell',url:'#wheretosell',act:async p=>{
   await p.fill('#wts-query','Canon AE-1 35mm film camera');await p.fill('#wts-zip','00000');await p.fill('#wts-cost','60');await click('#wts-run-btn')(p)}},
];
