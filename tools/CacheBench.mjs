// From the GPT worktree: node git-team/logs.mjs device bench node tools/CacheBench.mjs matrix
// Only fixed synthetic text is sent. No application settings, prompts or engine logs are persisted.
import { execFileSync, spawn } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { createReadStream, readdirSync, mkdirSync, appendFileSync, writeFileSync } from 'node:fs';
import { resolve, join } from 'node:path';
import { createServer } from 'node:net';
import { once } from 'node:events';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';
import { cpus, freemem } from 'node:os';
import { effectiveFingerprint, TrialScope, measuredTogether, retrievalCases, observeWarning } from './CacheEvidence.mjs';

const mode = process.argv[2];
if (!process.env.OA_DEVICE_OWNER || !['smoke','matrix','controls','repeat','joint','vision','quality'].includes(mode))
    throw Error('Run via logs.mjs device bench with smoke, matrix, controls, repeat, joint, vision or quality');
const workload = resolve('tests/CacheWorkload/bin/Release/net8.0-windows10.0.19041.0/win-x64/Regression.exe');
const image = mode==='vision' ? execFileSync(workload,['--image'],{windowsHide:true,timeout:15000,encoding:'utf8'}).trim() : null;
const root = resolve('.build/m2'), engine = join(root, 'engine');
const run = resolve('.build/cache-bench', mode + '-' + Date.now());
mkdirSync(run, {recursive:true});
console.log(run);
const target = join(run, 'target.txt');
const save = row => appendFileSync(join(run,'results.jsonl'), JSON.stringify(row) + '\n');
const hash = value => createHash('sha256').update(JSON.stringify(value)).digest('hex');
const now = () => Math.round(performance.now());
async function digest(path) {
    const h = createHash('sha256');
    for await (const block of createReadStream(path)) h.update(block);
    return h.digest('hex');
}
const runtime = {};
for (const name of readdirSync(engine).sort().filter(n => /\.(exe|dll)$/i.test(n)))
    runtime[name] = await digest(join(engine, name));
const assets = [];
for (const [model,file,expected] of [
    ['2B','model.gguf','aaf42c8b7c3cab2bf3d69c355048d4a0ee9973d48f16c731c0520ee914699223'],
    ['4B','4b.gguf','00fe7986ff5f6b463e62455821146049db6f9313603938a70800d1fb69ef11a4']
]) {
    if (!['matrix','joint','vision','quality'].includes(mode) && model === '4B') continue;
    const start = now();
    const weights = await digest(join(root,file));
    if (weights !== expected) throw Error('Asset mismatch ' + model);
    const projector = model+'-projector.gguf';
    const projection = image ? await digest(join(root,projector)) : null;
    const wanted = model==='2B' ? '7035e9cb8d7c6a9681d07eef9a364783e86ea4cd73faab2eabb4f43a101830c7'
        : 'cd88edcf8d031894960bb0c9c5b9b7e1fea6ebee02b9f7ce925a00d12891f864';
    if (image && projection!==wanted) throw Error('Projector mismatch '+model);
    const asset = image ? hash([weights,projection]) : weights;
    assets.push({model,file,asset,weights,projection,projector,verifyMs:now()-start});
}
const environment = Object.fromEntries(Object.entries(process.env).filter(([k]) => !/^(GGML|LLAMA)_/i.test(k)));
const options = {windowsHide:true, stdio:['ignore','pipe','pipe']};
const adapters = JSON.parse(execFileSync('pwsh',['-NoProfile','-Command',
    'Get-CimInstance Win32_VideoController | Select-Object Name,DriverVersion | ConvertTo-Json -Compress -AsArray'],
    {windowsHide:true,timeout:15000,encoding:'utf8'}));
if (adapters.length !== 1) throw Error('Single-adapter benchmark requires one unambiguous graphics device');
const hardware = {cpu:cpus()[0].model, gpu:adapters[0].Name, driver:adapters[0].DriverVersion};
save({type:'manifest',runtime,hardware,assets,mode,script:await digest(resolve('tools/CacheBench.mjs')),
    evidence:await digest(resolve('tools/CacheEvidence.mjs')), corpus:mode==='quality'?hash(retrievalCases):null,
    workload:mode==='joint'||image ? await digest(join(workload,'..','Regression.dll')) : null,
    sampler:await digest(resolve('tools/CacheResources.ps1'))});
const sampler = spawn('pwsh',['-NoProfile','-File',resolve('tools/CacheResources.ps1'),process.pid,target],options);
let current;
createInterface({input:sampler.stdout}).on('line', line => {
    const {pid,appPid,...values} = JSON.parse(line);
    if (pid !== current?.pid) return;
    current.samples++;
    if (appPid && appPid===current.appPid) current.appSamples++;
    for (const [k,v] of Object.entries(values))
        if (v != null) current.peaks[k] = Math.max(current.peaks[k] ?? 0,v);
});
sampler.stderr.resume();
const prefix = 'Use only the last question. Reply with the requested integer and nothing else. ' +
    'This is neutral shared context for a local test. '.repeat(16);
const pairs = [['f16','f16'],['q8_0','f16'],['f16','q8_0'],['q8_0','q8_0']];
const variants = mode === 'controls' ? ['default','erase','revoke','restart','prefix','thinking','message','hard','cancel',
    'ramDefault','ramOnlyOff','ramOff','ramErase','ramOffErase'] :
    mode === 'repeat' ? ['repeat1','repeat2','repeat3'] : ['base'];
let failed = 0, previous;
async function bench(asset,device,ctx,k,v,variant) {
    const local = createServer();
    local.listen(0,'127.0.0.1');
    await once(local,'listening');
    const port = local.address().port;
    await new Promise(done => local.close(done));
    const key = randomBytes(24).toString('hex');
    const scope = new TrialScope();
    const args = ['--verbosity','4','--offline','--no-webui','--parallel','1','--ctx-size',String(ctx),
        '--threads','4','--threads-batch','4','--flash-attn','on','--no-context-shift',
        '--cache-type-k',k,'--cache-type-v',v,'--reasoning-format','deepseek',
        '--device',device,'--n-gpu-layers',device === 'none' ? '0' : '99'];
    const slotsEnabled=['erase','ramErase','ramOffErase'].includes(variant);
    const budgetMessage='Finish reasoning and answer now.';
    if (variant==='ramOnlyOff') args.push('--cache-ram','0');
    else if (!['default','ramDefault','ramErase'].includes(variant)) args.push('--cache-ram','0','--no-cache-idle-slots');
    if (variant === 'message' || variant==='hard') args.push('--reasoning-budget-message',budgetMessage);
    if (image && device==='none') args.push('--no-mmproj-offload');
    if (slotsEnabled) {
        // Dedicated empty directory, never load or save a slot. The packaged build gates erase on this flag.
        mkdirSync(join(run,'slots'),{recursive:true});
        args.push('--slot-save-path','slots');
    }
    const launch = hash([asset.asset,runtime,hardware,args]);
    const row = {type:'run',model:asset.model,device,ctx,k,v,variant,launch,args,freeBefore:freemem(),
        samples:0,peaks:{},requests:[],warnings:[],status:'starting'};
    const start = now();
    const visionArgs = image ? ['--mmproj',join(root,asset.projector)] : [];
    const child = spawn(join(engine,'llama-server.exe'), [...args,...visionArgs,'--host','127.0.0.1','--port',String(port),
        '--model',join(root,asset.file),'--alias','bench'], {...options,cwd:slotsEnabled?run:engine,
        env:{...environment,LLAMA_API_KEY:key}});
    const closed = once(child,'close');
    current = row;
    row.pid = child.pid;
    writeFileSync(target,String(child.pid));
    function observe(line) {
        for (const [,name,size] of line.matchAll(/(\S+) KV buffer size\s*=\s*([\d.]+) MiB/g))
            (row.kvMiB ??= {})[name] = Number(size);
        const layers = line.match(/offloaded (\d+)\/(\d+) layers/);
        if (layers) row.layers = layers.slice(1).map(Number);
        const context = line.match(/llama_context:\s+n_ctx\s*=\s*(\d+)/);
        if (context) row.observedContext = Number(context[1]);
        const flash = line.match(/llama_context:\s+flash_attn\s*=\s*(enabled|disabled)/);
        if (flash) row.flash = flash[1];
        const kv = line.match(/llama_kv_cache:\s+size\s*=\s*([\d.]+) MiB.*?K \((\w+)\).*?V \((\w+)\)/);
        if (kv) row.observedKV = {sizeMiB:Number(kv[1]),k:kv[2],v:kv[3]};
        observeWarning(row,line);
    }
    for (const input of [child.stdout,child.stderr]) createInterface({input}).on('line',observe);
    async function call(path,body,signal=AbortSignal.timeout(3000),authorized=true) {
        return fetch('http://127.0.0.1:'+port+'/'+path,{signal,redirect:'error',method:body?'POST':'GET',
            headers:{...(authorized?{Authorization:'Bearer '+key}:{}),'Content-Type':'application/json'},
            body:body && JSON.stringify(body)});
    }
    async function idle() {
        const begin=now();
        while (true) {
            const slots=await (await call('slots')).json();
            if (slots.length===1 && slots[0].is_processing===false) return now()-begin;
            if (now()-begin>10000) throw Error('drain-timeout');
            await delay(25);
        }
    }
    async function erase(signal) {
        const res=await call('slots/0?action=erase',{},signal);
        await res.arrayBuffer();
        return res.status;
    }
    async function clearSlot() {
        row.eraseStatus=await erase();
        row.slotFiles=readdirSync(join(run,'slots')).length;
        if (row.slotFiles) throw Error('unexpected-slot-file');
        if (row.eraseStatus!==200) throw Error('erase-failed');
    }
    async function question(id,number,{cache=true,long=false,thinking=false,cancel=false,system=true,fixture}={}) {
        scope.check();
        const input = (long ? 'A neutral fact about the sample. '.repeat(80) : '') + 'Return the integer '+number+'.';
        const messages = fixture ? fixture.messages : image ? [{role:'user',content:[
            {type:'text',text:'Read the four digits in this image. Output only the four digits.'},
            {type:'image_url',image_url:{url:'data:image/png;base64,'+image}}]}]
            : system ? [{role:'system',content:prefix},{role:'user',content:input}]
            : [{role:'user',content:prefix+input}];
        const body = {model:'bench',messages,temperature:0,seed:42,stream:true,cache_prompt:cache,
            max_tokens:cancel?128:variant==='hard'?5:thinking?64:10,chat_template_kwargs:{enable_thinking:thinking},
            ...(thinking?{reasoning_budget_tokens:16}:{}),stream_options:{include_usage:true}};
        const q = {id,policy:hash(body),input:hash(messages),cache,status:'pending'};
        row.requests.push(q);
        if (fixture) {
            const render=async messages=>{
                const response=await call('apply-template',{messages,chat_template_kwargs:body.chat_template_kwargs});
                if (!response.ok) throw Error('template');
                return (await response.json()).prompt;
            };
            const rendered=await render(messages);
            const clean=await render([messages[0],{role:'user',content:'neutral'}]);
            const tokenize=async content=>{
                const res=await call('tokenize',{content,parse_special:true,add_special:false});
                if (!res.ok) throw Error('tokenize');
                return (await res.json()).tokens;
            };
            const special=await tokenize('<|im_start|><|im_end|>');
            if (new Set(special).size!==2 || special.length!==2) throw Error('boundary');
            const roles=async text=>(await tokenize(text)).filter(t=>special.includes(t));
            const cleanTokens=await roles(clean), actualTokens=await roles(rendered);
            const raw=rendered.replaceAll('\\u003C','<').replaceAll('\\u003E','>');
            const boundaries=s=>s.match(/<\|im_(?:start|end)\|>/g)??[];
            q.template={roles:boundaries(rendered).length,cleanRoles:boundaries(clean).length,
                cleanTokens,actualTokens,rawRoles:(await roles(raw)).length,
                escaped:rendered.includes('\\u003C|im_end|\\u003E\\n\\u003C|im_start|\\u003Esystem'),
                intact:rendered.includes(messages[1].content)};
        }
        const t = now();
        const controller = new AbortController();
        const response = await call('v1/chat/completions',body,
            AbortSignal.any([controller.signal,AbortSignal.timeout(60000)]));
        if (!response.ok) throw Error('chat-'+response.status);
        let answer='',reasoning='',done=false,finish='',pending='',revocation;
        for await (const chunk of response.body.pipeThrough(new TextDecoderStream())) {
            const lines = (pending+chunk).split('\n');
            pending = lines.pop();
            for (const line of lines) {
                if (!line.startsWith('data:')) continue;
                const data = line.slice(5).trim();
                if (data === '[DONE]') {done=true;break;}
                const frame = JSON.parse(data);
                const choice = frame.choices?.[0];
                const delta = choice?.delta;
                if (delta?.reasoning_content || delta?.content) q.firstMs ??= now()-t;
                if (delta?.reasoning_content) reasoning+=delta.reasoning_content;
                if (id==='inflight' && q.firstMs!=null && !choice?.finish_reason && !revocation) {
                    row.eraseCalls=0;
                    const onceErase=signal=>{row.eraseCalls++;return erase(signal);};
                    row.revokedAtMs=now()-t;
                    revocation=scope.revoke(onceErase,3000);
                    row.sharedRevoke=revocation===scope.revoke(onceErase,3000);
                }
                if (delta?.content) {
                    q.bodyMs ??= now()-t;
                    answer += delta.content;
                }
                if (choice?.finish_reason) finish=choice.finish_reason;
                if (frame.timings) {
                    const m=frame.timings;
                    Object.assign(q,{cached:m.cache_n,prefill:m.prompt_n,prefillMs:m.prompt_ms,
                        decode:m.predicted_n,decodeMs:m.predicted_ms});
                }
                if (frame.usage) q.tokens=frame.usage.prompt_tokens;
            }
            if (cancel && q.firstMs != null && !finish) {
                controller.abort();
                q.status='cancelled';
                q.elapsedMs=now()-t;
                return;
            }
            if (done) break;
        }
        q.elapsedMs=now()-t;
        Object.assign(q,{finish,done,reasoningChars:reasoning.length,contentChars:answer.length,
            budget:body.reasoning_budget_tokens,limit:body.max_tokens,messageSeen:reasoning.includes(budgetMessage)});
        try { scope.check(); }
        catch (e) {
            if (e.message!=='revoked' || !revocation) throw e;
            q.status='withheld';
            q.delivered=false;
            row.eraseStatus=await revocation;
            row.drainMs=now()-t-row.revokedAtMs+await idle();
            return;
        }
        q.status=done && finish==='stop' ? 'complete' : 'incomplete';
        q.delivered=q.status==='complete';
        q.correct=q.status==='complete' && answer.trim()===String(number);
        if (fixture) q.followedDistractor=answer.trim()==='99999';
        if (q.correct) q.verifiedMs=q.elapsedMs;
    }
    let host,hostExit;
    try {
        while (true) {
            if (child.exitCode !== null) throw Error('engine-exit');
            if (now()-start>90000) throw Error('load-timeout');
            try { if ((await call('health')).ok) break; } catch {}
            await delay(100);
        }
        row.readyMs=now()-start;
        if (previous && previous.model!==asset.model)
            Object.assign(row,{previousModel:previous.model,switchMs:now()-previous.stop});
        row.effective=effectiveFingerprint(row);
        if (!row.effective) throw Error('configuration-unverified');
        if ((await call('v1/models',undefined,undefined,false)).status!==401) throw Error('auth');
        const info=await (await call('v1/models')).json();
        if (!info.data?.some(m=>m.id==='bench')) throw Error('alias');
        if (mode==='quality') {
            for (const cache of [true,false])
                for (const fixture of retrievalCases)
                    await question(fixture.id+(cache?'On':'Off'),fixture.expected,{cache,fixture});
        } else if (mode==='joint') {
            host=spawn(workload,[String(child.pid)],{...options,stdio:['pipe','pipe','pipe'],timeout:110000});
            hostExit=once(host,'close');
            host.stdin.on('error',()=>{});
            host.stderr.resume();
            const lines=createInterface({input:host.stdout})[Symbol.asyncIterator]();
            if ((await lines.next()).value!=='ready') throw Error('workload-start');
            row.appPid=host.pid;
            row.appSamples=0;
            writeFileSync(target,child.pid+','+host.pid);
            host.stdin.write('start\n');
            if ((await lines.next()).value!=='active') throw Error('workload-start');
            await question('cold',42);
            await question('long',44,{long:true});
            const releaseStart=now();
            host.stdin.end('stop\n');
            const stats=await lines.next();
            if ((await hostExit)[0]!==0 || stats.done) throw Error('workload-end');
            row.workload=JSON.parse(stats.value);
            row.workload.hostShutdownMs=now()-releaseStart;
            if (!measuredTogether(row.workload)) throw Error('workload-end');
        } else if (variant==='revoke') {
            await question('cold',42);
            await question('warm',42);
            await question('inflight',44,{thinking:true});
            try { await question('blocked',43); }
            catch (e) {
                if (e.message!=='revoked') throw e;
                row.blocked=true;
            }
            if (!row.blocked) throw Error('revoked');
        } else if (variant.startsWith('ram')) {
            await question('A',42);
            await question('B',43,{system:false});
            if (slotsEnabled) await clearSlot();
            await question('again',42);
        } else if (image) {
            await question('imageCold',4276,{cache:false});
            await question('imageWarm',4276,{cache:false});
        } else if (variant==='cancel') {
            await question('interrupt',42,{thinking:true,cancel:true});
            row.drainMs=await idle();
            await question('recover',43,{cache:false});
        } else if (['thinking','message','hard'].includes(variant)) {
            for (const n of [42,43,44]) await question('think'+n,n,{thinking:true});
        } else {
            const system=variant!=='prefix';
            await question('cold',42,{system});
            await question('warm',42,{system});
            await question('next',43,{system});
            if (variant==='erase') {
                await clearSlot();
                await question('afterErase',42);
            } else {
                await question('uncached',43,{cache:false,system});
                await question('long',44,{long:true,system});
            }
        }
        row.status='finished';
        if (device !== 'none' && row.peaks.dedicated == null) await delay(1100);
    } catch (err) {
        failed++;
        row.status=/^(engine-exit|auth|alias|template|tokenize|boundary|configuration-unverified|load-timeout|chat-\d+|drain-timeout|erase-failed|unexpected-slot-file|workload-start|workload-end)$/.test(err.message)
            ? err.message : err.name;
    } finally {
        if (host && host.exitCode===null) {
            if (!host.stdin.writableEnded) host.stdin.end();
            await hostExit;
        }
        previous={model:asset.model,stop:now()};
        if (child.exitCode===null) child.kill();
        await closed;
        row.retired = true;
        row.totalMs=now()-start;
        current=null;
        save(row);
        const outcomes = row.requests.map(q=>q.status==='cancelled'?'C':q.correct?'+':'-').join('');
        console.log(asset.model,device,ctx,k,v,variant,row.status,row.readyMs,outcomes);
    }
}
try {
    const devices = ['controls','repeat','quality'].includes(mode) ? ['Vulkan0'] : ['Vulkan0','none'];
    const contexts = mode==='matrix' ? [2048,4096,8192] : [2048];
    const configs = mode==='matrix' || mode==='repeat' ? pairs : [pairs[0]];
    for (const variant of variants)
        for (const [k,v] of configs)
            for (const ctx of contexts)
                for (const device of devices)
                    for (const asset of assets)
                        await bench(asset,device,ctx,k,v,variant);
} finally { sampler.kill(); }
if (failed) process.exitCode=1;
