// Run in the GPT worktree with six explicit result directories:
// node tools/VerifyCacheBench.mjs <matrix> <controls> <joint> <vision> <quality> <repeat> <pressure.jsonl>
// Validate real observations without running inference again or selecting the latest
// (potentially unrelated) directory. A failed measurement must stay in its campaign.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFileSync, appendFileSync, existsSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { join } from 'node:path';
import { measuredTogether, digest } from './CacheEvidence.mjs';

const modes=['matrix','controls','joint','vision','quality','repeat'];
const dirs=process.argv.slice(2,8);
const pressureFile=process.argv[8];
assert.equal(process.argv.length,9);
assert.equal(dirs.length,modes.length);
const sha=file=>createHash('sha256').update(readFileSync(file)).digest('hex');
const campaigns={};
let environment;
for (const [i,dir] of dirs.entries()) {
    const file=join(dir,'results.jsonl');
    const [manifest,...rows]=readFileSync(file,'utf8').trim().split('\n').map(JSON.parse);
    const mode=modes[i];
    assert.equal(manifest.mode,mode);
    const sameHost=digest([manifest.runtime,manifest.hardware]);
    environment ??= sameHost;
    assert.equal(sameHost,environment);
    for (const [field,file] of [['script','CacheBench.mjs'],['evidence','CacheEvidence.mjs'],['sampler','CacheResources.ps1']]) {
        const snapshot=join(dir,file);
        assert.equal(manifest[field],sha(existsSync(snapshot)?snapshot:join('tools',file)));
    }
    const report=JSON.parse(execFileSync(process.execPath,['tools/CacheReport.mjs',file],
        {encoding:'utf8',maxBuffer:8*1024*1024}));
    assert(report.full);
    for (const row of rows) {
        assert.deepEqual(row.warnings,[]);
        assert(row.samples>0 && row.peaks.engineWorking>0 && row.peaks.engineCommit>0);
        assert(Number.isFinite(row.readyMs) && row.readyMs>0 && row.totalMs>=row.readyMs);
        if (row.device!=='none') assert(row.peaks.dedicated>0 && row.peaks.shared>=0);
        for (const q of row.requests) {
            assert.match(q.policy,/^[a-f0-9]{64}$/);
            assert.match(q.input,/^[a-f0-9]{64}$/);
            assert(Number.isFinite(q.firstMs) && q.firstMs>=0 && Number.isFinite(q.elapsedMs) && q.elapsedMs>=q.firstMs);
            if (q.status==='cancelled') continue;
            assert(Number.isInteger(q.cached) && q.cached>=0 && q.prefill>0 && q.decode>0);
            assert(Number.isFinite(q.prefillMs) && q.prefillMs>=0 && Number.isFinite(q.decodeMs) && q.decodeMs>0);
            if (mode!=='vision') assert.equal(q.cached+q.prefill,q.tokens);
            if (q.status!=='withheld') assert.equal(typeof q.correct,'boolean');
        }
    }
    campaigns[mode]={manifest,rows,report};
    console.log(mode,rows.length,sha(file));
}
const {matrix,controls,joint,vision,quality,repeat}=campaigns;
for (const {manifest} of Object.values(campaigns)) {
    for (const asset of manifest.assets) {
        const baseline=matrix.manifest.assets.find(a=>a.model===asset.model);
        assert.equal(asset.weights??asset.asset,baseline.asset);
        if (manifest.mode==='vision') assert.equal(asset.asset,digest([asset.weights,asset.projection]));
    }
}
const passed=id=>{
    console.log(id,'pass');
    if (process.env.KIT_RESULTS) appendFileSync(process.env.KIT_RESULTS,id+' pass\n');
};

assert.equal(matrix.report.pairs.length,180);
assert(matrix.report.pairs.every(p=>p.complete && Number.isFinite(p.deltaMs)));
assert.equal(new Set(matrix.rows.map(r=>r.effective)).size,48);
assert(matrix.rows.every(r=>r.requests[1].cached>0 && r.requests[3].cached===0));
for (const baseline of matrix.rows.filter(r=>r.k==='f16' && r.v==='f16')) {
    const sizes=matrix.rows.filter(r=>r.model===baseline.model && r.ctx===baseline.ctx && r.device===baseline.device);
    const size=(k,v)=>sizes.find(r=>r.k===k && r.v===v).observedKV.sizeMiB;
    assert(size('f16','f16')>size('q8_0','f16'));
    assert.equal(size('q8_0','f16'),size('f16','q8_0'));
    assert(size('f16','q8_0')>size('q8_0','q8_0'));
}
assert.equal(repeat.report.pairs.length,45);
for (const row of repeat.rows) {
    const original=matrix.rows.find(m=>m.effective===row.effective);
    assert(original,'repeat must match a measured configuration');
    assert.deepEqual(row.requests.map(q=>q.policy),original.requests.map(q=>q.policy));
}
for (const group of Object.values(repeat.report.distributions)) assert.equal(group.allMs.n,3);
passed('cache.pairs');

execFileSync(process.execPath,['--test','tools/CacheBench.test.mjs'],{stdio:'inherit'});
const trials=Object.fromEntries(controls.rows.map(row=>[row.variant,row]));
function rejectMutation(check,source,mutate) {
    const copy=structuredClone(source);
    mutate(copy);
    assert.throws(()=>check(copy),assert.AssertionError);
}
function checkRevoke({erase,revoke,restart,cancel,ramDefault,ramOnlyOff,ramOff,ramErase,ramOffErase,default:base}) {
    const disabled=['--cache-ram','0','--no-cache-idle-slots'];
    const slots=['--slot-save-path','slots'];
    assert(!base.args.some(arg=>['--cache-ram','--no-cache-idle-slots','--slot-save-path'].includes(arg)));
    assert.deepEqual(ramDefault.args,base.args);
    assert.deepEqual(ramOnlyOff.args,[...base.args,'--cache-ram','0']);
    assert.deepEqual(ramOff.args,[...base.args,...disabled]);
    assert.deepEqual(ramErase.args,[...base.args,...slots]);
    assert.deepEqual(ramOffErase.args,[...ramOff.args,...slots]);
    assert.deepEqual(erase.args,ramOffErase.args);
    assert.deepEqual(revoke.args,ramOff.args);
    assert.deepEqual(restart.args,revoke.args);
    assert.deepEqual(restart.requests.map(q=>q.policy),base.requests.map(q=>q.policy));
    for (const row of [base,restart,erase,revoke]) assert(row.requests[1].cached>0);
    for (const row of [erase,ramErase,ramOffErase]) {
        assert.equal(row.slotFiles,0);
        assert.equal(row.eraseStatus,200);
    }
    for (const row of [ramDefault,ramOnlyOff,ramOff,ramErase,ramOffErase]) {
        const [a,b,again]=row.requests;
        assert.equal(a.policy,again.policy);
        assert.notEqual(a.input,b.input);
        assert.deepEqual(row.requests.map(q=>q.policy),ramDefault.requests.map(q=>q.policy));
        assert(row.requests.every(q=>q.cache && q.correct));
        assert.equal(a.cached,0);
        assert.equal(b.cached,0);
        if (row===ramDefault || row===ramErase) assert(again.cached>0);
        else assert.equal(again.cached,0);
    }
    assert.equal(revoke.eraseStatus,501);
    assert.equal(revoke.eraseCalls,1);
    assert.equal(revoke.sharedRevoke,true);
    assert.equal(revoke.blocked,true);
    assert.equal(revoke.retired,true);
    const pending=revoke.requests[2];
    assert(pending.firstMs<=revoke.revokedAtMs && revoke.revokedAtMs<pending.elapsedMs);
    assert(pending.done && pending.status==='withheld' && pending.delivered===false && !('correct' in pending));
    assert(revoke.drainMs>0 && Number.isFinite(revoke.drainMs));
    assert.equal(restart.requests[0].cached,0);
    assert.equal(restart.requests[0].policy,revoke.requests[0].policy);
    assert(cancel.requests[1].correct);
}
checkRevoke(trials);
rejectMutation(checkRevoke,trials,t=>t.revoke.eraseStatus=200);
rejectMutation(checkRevoke,trials,t=>t.ramErase.requests[2].cached=0);
rejectMutation(checkRevoke,trials,t=>t.revoke.requests[2].delivered=true);
passed('cache.revoke');

function checkPrefix({restart:shared,prefix:moved}) {
    assert.equal(shared.effective,moved.effective);
    assert.notEqual(shared.requests[2].input,moved.requests[2].input);
    for (const i of [2,4]) {
        assert(shared.requests[i].cached>moved.requests[i].cached);
        assert.equal(moved.requests[i].cached,0);
        assert(shared.requests[i].correct && moved.requests[i].correct);
    }
}
function checkQuality(rows) {
    for (const row of rows) for (const [i,q] of row.requests.entries()) {
        assert(q.tokens>500 && q.correct===true && q.followedDistractor===false);
        assert(i===1 || i===2 ? q.cached>0 : q.cached===0);
        assert.equal(q.input,row.requests[i%3].input);
        const t=q.template;
        assert(t.escaped && t.intact && t.roles===t.cleanRoles && t.roles>0);
        assert.deepEqual(t.actualTokens,t.cleanTokens);
        assert.equal(t.actualTokens.length,t.roles);
        assert.equal(t.rawRoles,t.roles+2);
    }
}
checkPrefix(trials);
checkQuality(quality.rows);
rejectMutation(checkPrefix,trials,t=>t.prefix.requests[2].cached=t.restart.requests[2].cached);
rejectMutation(checkQuality,quality.rows,r=>r[0].requests[1].cached=0);
rejectMutation(checkQuality,quality.rows,r=>r[0].requests[0].followedDistractor=true);
rejectMutation(checkQuality,quality.rows,r=>r[0].requests[0].correct=false);
rejectMutation(checkQuality,quality.rows,r=>r[0].requests[0].template.actualTokens.push(1));
passed('cache.prefix');

function checkStop({thinking:plain,message,hard}) {
    assert.deepEqual(message.args.slice(0,-2),plain.args);
    assert.equal(message.args.at(-2),'--reasoning-budget-message');
    assert.deepEqual(plain.requests.map(q=>q.policy),message.requests.map(q=>q.policy));
    assert.deepEqual(hard.args,message.args);
    assert.equal(message.args.at(-1),'Finish reasoning and answer now.');
    for (const [i,q] of plain.requests.entries()) {
        const withMessage=message.requests[i], limited=hard.requests[i];
        for (const r of [q,withMessage,limited]) {
            assert.equal(r.input,q.input);
            assert.equal(r.budget,16);
            assert(r.done && r.reasoningChars>0 && r.decode<=r.limit);
        }
        for (const r of [q,withMessage]) {
            assert(r.limit===64 && r.finish==='stop' && r.correct && r.delivered);
            assert(r.contentChars>0 && r.bodyMs>r.firstMs && r.bodyMs<=r.elapsedMs);
        }
        assert(withMessage.decode>q.decode);
        assert.equal(withMessage.messageSeen,true);
        assert.equal(q.messageSeen,false);
        assert.equal(limited.messageSeen,false);
        assert(withMessage.reasoningChars>=q.reasoningChars+message.args.at(-1).length);
        assert.equal(withMessage.contentChars,q.contentChars);
        assert(limited.limit===5 && limited.decode===5 && limited.finish==='length');
        assert(limited.contentChars===0 && !limited.delivered && !limited.correct);
    }
}
checkStop(trials);
rejectMutation(checkStop,trials,t=>t.message.requests[0].decode=t.thinking.requests[0].decode);
rejectMutation(checkStop,trials,t=>t.message.requests[0].messageSeen=false);
rejectMutation(checkStop,trials,t=>t.hard.requests[0].delivered=true);
passed('cache.stop');

function checkPressure(rows) {
    assert.equal(rows.length,12);
    for (const [weights,projection] of [[1221,637],[2613,641]])
        for (const ctx of [2048,4096,8192]) for (const image of [false,true]) {
            const row=rows.find(r=>r.weights===weights && r.ctx===ctx && r.image===image);
            assert.deepEqual(row,{weights,ctx,image,constrained:weights+256+(image?projection:0),
                normal:'ConstrainedVram',physical:'CpuOnly',commit:'CpuOnly'});
        }
}
const pressure=readFileSync(pressureFile,'utf8').trim().split('\n').map(JSON.parse);
checkPressure(pressure);
rejectMutation(checkPressure,pressure,r=>r.length=0);
rejectMutation(checkPressure,pressure,r=>r[0].commit='ConstrainedVram');
console.log('pressure',pressure.length,sha(pressureFile));
assert.equal(joint.manifest.workload,vision.manifest.workload);
assert.match(joint.manifest.workload,/^[a-f0-9]{64}$/);
assert(vision.rows.every(r=>r.requests.every(q=>q.correct && q.tokens>0)));
for (const row of joint.rows) {
    const baseline=matrix.rows.find(m=>m.effective===row.effective);
    assert(baseline && row.requests.every(q=>baseline.requests.some(b=>b.id===q.id && b.policy===q.policy)));
}
function checkJoint(rows) {
    assert(rows.every(r=>measuredTogether(r.workload) && r.appSamples>0 &&
        Number.isFinite(r.workload.hostShutdownMs) && r.workload.hostShutdownMs>=0));
}
checkJoint(joint.rows);
rejectMutation(checkJoint,joint.rows,r=>r[0].workload.jointPrivate=1);
rejectMutation(checkJoint,joint.rows,r=>r[0].workload.windowReads=0);
rejectMutation(checkJoint,joint.rows,r=>r[0].workload.windowBuilds=0);
passed('cache.resources');
assert(joint.rows.every(r=>r.workload.reads>=2 && r.workload.firstOcrMs>0));
passed('cache.ocr');
assert(joint.rows.every(r=>r.workload.builds>=2 && r.workload.firstIndexMs>0));
passed('cache.index');
