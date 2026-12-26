// Run with Node.js and Playwright. No API calls, real settings or desktop instance required.
const {chromium}=require("playwright");
const assert=require("node:assert/strict");
const {pathToFileURL}=require("node:url");
const path=require("node:path");
const fs=require("node:fs");
const root=pathToFileURL(path.join(__dirname,"prototype.html")).href;
(async()=>{
 const browser=await chromium.launch({channel:process.env.OA_BROWSER||"msedge",headless:true});
 try{
 const p=await browser.newPage({viewport:{width:870,height:830},deviceScaleFactor:1});
 const errors=[]; p.on('pageerror',e=>errors.push(e.message));
 const requests=[]; await p.route(/^https?:/,r=>{requests.push(r.request().url());return r.abort()});
 p.setDefaultTimeout(3600);
 const wait=ms=>p.waitForTimeout(ms), box=sel=>p.locator(sel).first().boundingBox();
 const click=sel=>p.locator(sel).first().click();
 const go=async(view="tray",idx=0,open=1,theme="")=>{await p.goto(root+"?view="+view+"&case="+idx+"&open="+open+"&theme="+theme);await wait(260)};
 async function shot(name,w,h){
 if(!process.argv.includes("--screens"))return;
 const b=await box("#stage");
 await p.screenshot({path:path.join(__dirname,"screens",name+".png"),clip:{x:b.x+(b.width-w)/2,y:b.y+(b.height-h)/2,width:w,height:h}});
 }
 await go();
 assert.equal(await p.locator('[aria-checked=true]').innerText().then(x=>x.includes('4B')),true);
 await p.locator('[data-do=select0]').hover();await wait(160);
 await shot('tray',620,348);
 let before=await box('.tray');await click('[data-do=select0]');await wait(200);
 assert.match(await p.locator(".value").first().textContent(),/2B/);
 await click('.trigger');await wait(230);assert.deepEqual(await box('.tray'),before);
 await p.keyboard.press("Escape");assert.equal(await p.locator('.menu.open').count(),0);
 await p.keyboard.press('ArrowRight');await p.keyboard.press('ArrowDown');
 assert.equal(await p.evaluate(()=>document.activeElement.dataset.do),'select1');
 await p.keyboard.press('Enter');assert.match(await p.locator('.value').first().textContent(),/4B/);
 console.log("PASS selection, keyboard, stationary parent");
 await p.mouse.move(1,1);
 await go('tray',1,1,'dark');await shot('left-dark',620,348);
 assert.ok((await box('.menu')).x<(await box('.tray')).x);
 await go('tray',2);await shot('compact',360,332);assert.equal(await p.locator('.inside').count(),1);
 await click('.back');await wait(180);assert.equal(await p.locator('.menu').count(),0);
 await go('tray',3);await shot('long',620,550);
 assert.equal(await p.locator('.choice').count(),13);
 const manage=await box('.manage');await p.locator('.list').evaluate(el=>el.scrollTop=el.scrollHeight);assert.deepEqual(await box('.manage'),manage);
 await click('.manage');assert.equal(await p.locator('h2').textContent(),'本机模型');
 console.log("PASS mirrored, compact, scroll, manage destination");
 await go("settings",0);await shot('settings',764,524);
 assert.equal(await p.locator('.manage').count(),0);await click('[data-do=select0]');
 assert.equal(await p.locator('[data-do=save]').textContent(),'保存并切换');
 await click('[data-do=cancel]');assert.match(await p.locator('.value').first().textContent(),/4B/);
 await click('[data-do=settings]');await click('.trigger');await click('[data-do=select0]');await click('[data-do=save]');assert.match(await p.locator('.value').first().textContent(),/2B/);
 console.log('PASS settings draft, cancel and commit');
 await go("settings",3,0);await shot('online',764,524);
 await go("settings",1,0);await shot('keys',764,524);
 await go("settings",2,0);await shot('local',764,524);
 await go('answer',0,0);await shot('short',490,262);
 await click('[data-do=prev]');assert.equal(await p.locator('pre').count(),1);await p.mouse.move(1,1);await shot('code',490,398);
 await go('answer',0,1);await shot('dropdown',490,368);
 await go('answer',3,0);await shot('empty',490,242);
 await go('answer',4,0);await shot('working',490,260);
 await go('answer',5,0);await shot('failed',490,242);
 await go('capture',0,0);await shot('capture',634,178);
 await go('capture',1,0,'dark');await shot('capture-narrow',408,250);
 assert.ok(await p.locator('.target strong').evaluate(e=>e.getBoundingClientRect().height>24));
 await click('[data-do=dismiss]');await click('[data-do=retry]');await click('[data-do=mockSend]');
 assert.match(await p.locator('[role=status]').textContent(),/未发送/);
 await go('tray',0,0);await p.selectOption('#speed','4');await click('.trigger');await wait(85);
 await click('.trigger');await click('.trigger');await wait(850);assert.equal(await p.locator('.menu.open').count(),1);
 await p.selectOption('#speed','0');await click('.trigger');assert.equal(await p.locator('.menu').count(),0);
 console.log('PASS capture layout, 4x reversal and reduced motion');
 for(const w of [320,560,870]){await p.setViewportSize({width:w,height:850});for(const [v,c] of [['tray',0],['tray',3],['answer',0],['settings',0]]){
 await go(v,c);const a=await box('#stage'),b=await box('.menu');assert.ok(b.x>=a.x-1&&b.x+b.width<=a.x+a.width+1&&b.y>=a.y-1&&b.y+b.height<=a.y+a.height+1,v+' '+w);
 assert.equal(await p.locator('.menu').evaluate(m=>getComputedStyle(m).borderTopLeftRadius),'12px');}}
 console.log("PASS 12px radius and menu bounds at 320, 560, 870");
 await p.goto(pathToFileURL(path.join(__dirname,'original.html')).href);
 await wait(350);const f=p.frames().find(f=>f!==p.mainFrame());assert.ok(f);assert.equal(await f.locator('.oa').count(),2);
 assert.equal(await f.locator('.oa').first().evaluate(e=>getComputedStyle(e).getPropertyValue('--rad').trim()),'12px');
 assert.deepEqual(requests,[]);assert.deepEqual(errors,[]);console.log('PASS exported original, offline loading and page errors');
 }finally{await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1})
