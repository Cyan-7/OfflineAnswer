// node tools/CacheReport.mjs .build/cache-bench/matrix-.../results.jsonl
// Each file is a separate campaign. Never pool devices, context sizes or models as repeats.
import { readFileSync } from 'node:fs';
import { digest, effectiveFingerprint, measuredTogether, retrievalCases } from './CacheEvidence.mjs';
import assert from 'node:assert/strict';

const [manifest,...runs] = readFileSync(process.argv[2],'utf8').trim().split('\n').map(JSON.parse);
assert.equal(manifest.type,'manifest');
assert(['controls','smoke','matrix','repeat','vision','joint','quality'].includes(manifest.mode));
const quality = manifest.mode==='quality';
if (quality) assert.equal(manifest.corpus,digest(retrievalCases));
const groups = new Map();
const expected = ['cold','warm','next','uncached','long'];
const summarize = values => {
    const sorted = values.filter(Number.isFinite).sort((a,b)=>a-b);
    if (!sorted.length) return null;
    const percentile = p => sorted[Math.ceil(sorted.length*p)-1];
    return {n:sorted.length,mean:sorted.reduce((a,b)=>a+b,0)/sorted.length,p50:percentile(.5),p95:percentile(.95)};
};
const controls = manifest.mode === 'controls';
const expectedGroups = new Set();
const repeats=manifest.mode==='repeat';
const devices=controls || repeats || quality ? ['Vulkan0'] : ['Vulkan0','none'];
const contexts=manifest.mode==='matrix' ? [2048,4096,8192] : [2048];
const models=['matrix','joint','vision','quality'].includes(manifest.mode) ? ['2B','4B'] : ['2B'];
for (const device of devices)
    for (const ctx of contexts)
        for (const model of models)
            for (const suffix of repeats ? ['/repeat1','/repeat2','/repeat3'] : [''])
                expectedGroups.add([model,device,ctx].join('/')+suffix);
const expectedConfigs=controls ? ['default','erase','revoke','restart','prefix','thinking','message','hard','cancel',
    'ramDefault','ramOnlyOff','ramOff','ramErase','ramOffErase'] :
    manifest.mode==='matrix' || repeats ? ['f16/f16','q8_0/f16','f16/q8_0','q8_0/q8_0'] : ['f16/f16'];
const byModel = new Map(manifest.assets.map(a => [a.model,a.asset]));
const rows = [];
for (const r of runs) {
    assert.equal(r.type,'run');
    assert(byModel.has(r.model));
    assert.equal(r.launch,digest([byModel.get(r.model),manifest.runtime,manifest.hardware,r.args]));
    for (const [flag,value] of [['--device',r.device],['--ctx-size',String(r.ctx)],
        ['--cache-type-k',r.k],['--cache-type-v',r.v]]) {
        assert(r.args.includes(flag));
        assert.equal(r.args[r.args.indexOf(flag)+1],value);
    }
    const group = [r.model,r.device,r.ctx].join('/') + (repeats ? '/'+r.variant : '');
    const config = controls ? r.variant : r.k+'/'+r.v;
    assert(expectedGroups.has(group) && expectedConfigs.includes(config),'unexpected configuration');
    if (!groups.has(group)) groups.set(group,new Map());
    const configs = groups.get(group);
    assert(!configs.has(config),'duplicate cell '+group+'/'+config);
    configs.set(config,r);
    const metrics = {};
    for (const q of r.requests) {
        assert(!Object.hasOwn(metrics,q.id));
        metrics[q.id] = {status:q.status,correct:q.correct,firstMs:q.firstMs,bodyMs:q.bodyMs,
            elapsedMs:q.elapsedMs,cached:q.cached,prompt:q.tokens,finish:q.finish,decode:q.decode,
            reasoningChars:q.reasoningChars,contentChars:q.contentChars,limit:q.limit,budget:q.budget,
            messageSeen:q.messageSeen,delivered:q.delivered,template:q.template,followedDistractor:q.followedDistractor,
            prefillPerSecond:q.prefillMs>0 ? q.prefill*1000/q.prefillMs : null,
            decodePerSecond:q.decodeMs>0 ? q.decode*1000/q.decodeMs : null};
    }
    rows.push({group,config,status:r.status,readyMs:r.readyMs,peaks:r.peaks,samples:r.samples,
        previousModel:r.previousModel,switchMs:r.switchMs,warnings:r.warnings,
        observedKV:r.observedKV??null,layers:r.layers,observedContext:r.observedContext,
        effective:r.effective,workload:r.workload,eraseStatus:r.eraseStatus,drainMs:r.drainMs,metrics});
}
const pairs=[];
if (!controls) {
    for (const [group,configs] of groups) {
        const baseline=configs.get('f16/f16');
        if (!baseline) continue;
        for (const [config,r] of configs) {
            if (r===baseline) continue;
            const strip = args => args.map((value,i) =>
                ['--cache-type-k','--cache-type-v'].includes(args[i-1]) ? '*' : value);
            assert.deepEqual(strip(r.args),strip(baseline.args));
            for (const id of expected) {
                const a=baseline.requests.find(q=>q.id===id), b=r.requests.find(q=>q.id===id);
                if (a && b) assert.equal(a.policy,b.policy);
                const complete=a?.status==='complete' && b?.status==='complete';
                pairs.push({group,config,id,complete,regression:a?.correct===true && b?.correct!==true,
                    deltaMs:complete ? b.elapsedMs-a.elapsedMs : null});
            }
        }
    }
}
const summary = {};
const repeatedSamples = new Map();
for (const item of rows) {
    const requests=Object.values(item.metrics);
    const success=requests.filter(q=>q.status==='complete');
    summary[item.group+'/'+item.config]={
        measured:requests.length,
        complete:success.length,
        correct:success.filter(q=>q.correct).length,
        cancelled:requests.filter(q=>q.status==='cancelled').length
    };
    if (repeats) {
        for (const [id,q] of Object.entries(item.metrics)) {
            const key=item.config+'/'+id;
            if (!repeatedSamples.has(key)) repeatedSamples.set(key,[]);
            repeatedSamples.get(key).push(q);
        }
    } else if (['thinking','message','hard'].includes(item.config)) {
        repeatedSamples.set(item.config,requests);
    }
}
const distributions = {};
for (const [key,requests] of repeatedSamples) {
    const success=requests.filter(q=>q.status==='complete');
    distributions[key]={
        allMs:summarize(requests.map(q=>q.elapsedMs)),
        completeMs:summarize(success.map(q=>q.elapsedMs)),
        firstMs:summarize(requests.map(q=>q.firstMs)),
        bodyMs:summarize(requests.map(q=>q.bodyMs))
    };
}
const expectedRuns=expectedGroups.size*expectedConfigs.length;
function validSequence(r) {
    if (r.status!=='finished' || !r.retired || !r.effective || effectiveFingerprint(r)!==r.effective ||
        !Array.isArray(r.warnings) || r.warnings.length) return false;
    const previous=runs[runs.indexOf(r)-1];
    if (previous && previous.model!==r.model && (r.previousModel!==previous.model ||
        !Number.isFinite(r.switchMs) || r.switchMs<r.readyMs)) return false;
    if (manifest.mode==='joint' && !measuredTogether(r.workload)) return false;
    if (r.variant==='revoke' && (!r.blocked || r.eraseStatus!==501)) return false;
    if (r.variant==='restart' && runs[runs.indexOf(r)-1]?.variant!=='revoke') return false;
    if (quality) {
        return r.requests.length===2*retrievalCases.length && r.requests.every((q,i)=>{
            const fixture=retrievalCases[i%retrievalCases.length];
            const on=i<retrievalCases.length;
            return q.id===fixture.id+(on?'On':'Off') && q.cache===on && q.input===digest(fixture.messages)
                && (on && i>0 ? q.cached>0 : q.cached===0) && q.status==='complete' && q.correct===true &&
                q.followedDistractor===false && q.template?.escaped && q.template.intact &&
                q.template.roles>0 && q.template.roles===q.template.cleanRoles;
        });
    }
    const ids = r.variant.startsWith('ram') ? ['A','B','again'] :
        manifest.mode==='joint' ? ['cold','long'] :
        manifest.mode==='vision' ? ['imageCold','imageWarm'] : {
        revoke:['cold','warm','inflight'],
        hard:['think42','think43','think44'],
        cancel:['interrupt','recover'],
        erase:['cold','warm','next','afterErase'],
        thinking:['think42','think43','think44'],
        message:['think42','think43','think44']
    }[r.variant] ?? expected;
    if (r.requests.length!==ids.length) return false;
    return r.requests.every((q,i) => {
        if (q.id!==ids[i]) return false;
        if (q.id==='inflight') return q.status==='withheld' && q.delivered===false && q.done && q.finish==='stop';
        if (r.variant==='hard') return q.status==='incomplete' && q.finish==='length' && q.decode===5 && !q.delivered;
        if (q.id==='interrupt') return q.status==='cancelled' && Number.isFinite(r.drainMs);
        if (q.id==='afterErase' && (r.eraseStatus!==200 || r.slotFiles!==0)) return false;
        if (['cold','uncached','afterErase','recover','imageCold','imageWarm'].includes(q.id) && q.cached!==0) return false;
        return q.status==='complete' && Number.isFinite(q.cached) && Number.isFinite(q.tokens);
    });
}
const incomplete=runs.filter(r=>!validSequence(r));
const full = runs.length===expectedRuns && !incomplete.length &&
    (manifest.mode!=='matrix' || (groups.size===12 && pairs.length===180 && pairs.every(p=>p.complete)));
const failures = incomplete.map(({model,device,ctx,k,v,variant,status})=>({model,device,ctx,k,v,variant,status}));
const limits={
    scope:manifest.mode==='matrix'?'KV and context matrix':'2048 only; f16/f16 except repeat',
    tails:'Nearest-rank P95 for n=3 is max. Thinking includes one cold and two subsequent questions.',
    switchMs:'Previous idle process shutdown request through next ready. Excludes model file verification.',
    memory:'Sampled process peaks. OCR and index included once in host. Missing GPU counters are unknown.',
    coverage:'Synthetic inputs and authorization scope. No desktop UI, real UMA, driver reset or memory exhaustion.'
};
console.log(JSON.stringify({mode:manifest.mode,expectedRuns,full,runs:runs.length,limits,
    failures,summary,distributions,rows,pairs},null,2));
if (!full) process.exitCode=1;
