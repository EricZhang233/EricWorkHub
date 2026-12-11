const assert = require('node:assert/strict');
const {publish_notes: script} = JSON.parse(require('node:fs').readFileSync(0, 'utf8'));
const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
const publishNotes = new AsyncFunction('github', 'context', 'require', script);
const tagNotes = 'Tagged final notes';

function environment({event = {}, state = {}, notes = tagNotes} = {}) {
    const release = {id: 17, tag_name: 'v1.0.0', published_at: '2026-12-01T00:00:00Z', draft: false, ...event};
    const current = {...release, ...state};
    const repo = {owner: 'owner', repo: 'EricWorkHub'};
    const updates = [];
    const github = {rest: {repos: {
        getRelease: async request => {
            assert.deepEqual(request, {...repo, release_id: release.id});
            return {data: current};
        },
        updateRelease: async request => { updates.push(request); }
    }}};
    function readNotes(module) {
        assert.equal(module, 'fs');
        return {readFileSync(file, encoding) {
            assert.equal(file, '.releasenote.md');
            assert.equal(encoding, 'utf8');
            return notes;
        }};
    }
    return {run: () => publishNotes(github, {repo, payload: {release}}, readNotes), updates};
}

(async () => {
    let checks = 0;
    for (const [options, body] of [
        [{}, tagNotes],
        [{event: {body: '[no-release]'}}, tagNotes],
        [{event: {body: '[build-in-progress]'}}, tagNotes]
    ]) {
        const {run, updates} = environment(options);
        await run();
        assert.deepEqual(updates, [{owner: 'owner', repo: 'EricWorkHub', release_id: 17, body}]);
        checks++;
    }
    for (const [options, error] of [
        [{notes: '  '}, /notes are empty/],
        [{event: {tag_name: 'test'}}, /Missing release identity/],
        [{state: {id: 18}}, /Release state changed/],
        [{state: {tag_name: 'v1.0.1'}}, /Release state changed/],
        [{state: {draft: true}}, /Release state changed/],
        [{state: {published_at: '2026-12-02T00:00:00Z'}}, /Release state changed/]
    ]) {
        const {run, updates} = environment(options);
        await assert.rejects(run(), error);
        assert.deepEqual(updates, []);
        checks++;
    }
    process.stdout.write(`PASS ${checks} isolated release note scenarios execute the actual workflow JavaScript\n`);
})().catch(error => { console.error(error); process.exitCode = 1; });
