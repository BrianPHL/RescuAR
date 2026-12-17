import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash, randomBytes, randomUUID, webcrypto } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { stripTypeScriptTypes } from 'node:module';
import vm from 'node:vm';

// Exercise the complete local function with synthetic data. No network, project keys or real accounts.
const source = readFileSync(new URL('../supabase/functions/rbac-admin-provision/index.ts', import.meta.url), 'utf8');
const handler = new vm.Script(stripTypeScriptTypes(source.replace(/^import .*?supabase-js.*$/m, '')));
const site = 'https://admin.example.invalid';
const actor = randomUUID();
const token = randomUUID();
const serviceKey = randomUUID();
const issued = 'Example!4-' + randomBytes(24).toString('hex');
const replacement = 'Example!9-' + randomBytes(16).toString('hex');
const hash = createHash('sha256').update(issued).digest('hex');
const privateValues = [actor, token, serviceKey, issued, replacement, hash, 'private@example.invalid'];
const privateMessage = privateValues.join(' ');

async function simulate({ error = null, throws = false, wrongAccount = false, pending = true,
  failCompletion = false, temporaryPassword = issued, newPassword = replacement } = {}) {
  const logs = [];
  let serve, updates = 0, completions = 0;
  const environment = { SUPABASE_URL: site, SUPABASE_SERVICE_ROLE_KEY: serviceKey, RESCUAR_ADMIN_ALLOWED_ORIGINS: site };
  const client = {
    auth: {
      getUser: async () => ({ data: { user: { id: actor } } }),
      admin: {
        updateUserById: async (id, values) => {
          updates++;
          assert.ok(id === actor && values.password === newPassword);
          if (throws) throw error;
          return { data: error ? null : { user: { id: wrongAccount ? randomUUID() : actor } }, error };
        },
      },
    },
    from(table) {
      assert.equal(table, 'rbac_password_setup');
      return {
        select() { return this; },
        eq() { return this; },
        async maybeSingle() { return { data: { must_change_password: pending, temporary_password_sha256: hash } }; },
      };
    },
    async rpc(procedure, params) {
      assert.equal(procedure, 'rbac_complete_password_setup');
      assert.ok(params.p_user_id === actor);
      completions++;
      return { error: failCompletion ? { message: privateMessage } : null };
    },
  };
  handler.runInNewContext({
    Deno: { env: { get: key => environment[key] }, serve: fn => { serve = fn; } },
    createClient: () => client, crypto: webcrypto, Response, TextEncoder, btoa,
    console: { error: value => logs.push(value) },
  });
  const response = await serve(new Request(site, {
    method: 'POST', headers: { Origin: site, Authorization: 'Bearer ' + token, 'Content-Type': 'application/json' },
    body: JSON.stringify({ action: 'complete_first_login', temporaryPassword, newPassword }),
  }));
  const body = await response.json();
  assert.equal(response.headers.get('cache-control'), 'no-store');
  assert.equal(response.headers.get('access-control-allow-origin'), site);
  for (const secret of privateValues) assert.ok(!JSON.stringify([body, logs]).includes(secret), 'Unexpected private data in output');
  return { status: response.status, body, updates, completions, logs };
}

for (const [name, status, code, reasons, expected, pattern] of [
  ['password length', 422, 'weak_password', ['length'], 422, /length/],
  ['character set', 422, 'weak_password', ['characters'], 422, /mix of characters/],
  ['exposed password', 422, 'weak_password', ['pwned'], 422, /exposed/],
  ['policy unspecified', 422, 'weak_password', [], 422, /requirements/],
  ['same password', 422, 'same_password', [], 422, /current/],
  ['rate limit', 429, 'over_request_rate_limit', [], 429, /Too many/],
  ['server authorization', 403, 'not_admin', [], 503, /denied/],
  ['validation', 422, 'validation_failed', [], 422, /update details/],
  ['database or Auth failure', 500, 'unexpected_failure', [], 503, /Postgres/],
  ['connection loss', 0, undefined, [], 503, /could not confirm/],
  ['unknown code is filtered', 400, privateMessage, [], 503, /could not be confirmed/],
]) {
  test(name, async () => {
    const result = await simulate({error: { status, code, message: privateMessage, reasons: [...reasons, privateMessage] }});
    assert.equal(result.updates, 1);
    assert.equal(result.completions, 0);
    assert.equal(result.status, expected);
    assert.match(result.body.error, pattern);
    assert.equal(result.logs.length, 1);
    const entry = JSON.parse(result.logs[0]);
    assert.equal(entry.event,'first_login_update_failed');
    assert.equal(entry.auth_status, status);
    assert.equal(entry.auth_code, !code || code === privateMessage ? 'unclassified' : code);
    assert.deepEqual(entry.rules, reasons);
    assert.match(entry.reference,/^[a-f0-9-]{36}$/);
    assert.ok(result.body.error.includes(entry.reference));
  });
}

for (const [name, options, status] of [
  ['wrong temporary password', { temporaryPassword: randomUUID() }, 403],
  ['invalid new password', { newPassword: 'short' }, 400],
  ['reusing temporary password', { newPassword: issued }, 400],
  ['no pending setup', { pending: false }, 403],
]) {
  test(name, async () => {
    const result = await simulate(options);
    assert.equal(result.status, status);
    assert.equal(result.updates + result.completions + result.logs.length, 0);
  });
}

test('exception and mismatched account never activate the role', async () => {
  for (const options of [{throws:true, error:new Error(privateMessage)}, {wrongAccount:true}]) {
    const result = await simulate(options);
    assert.equal(result.status, 503);
    assert.equal(result.completions, 0);
    assert.equal(result.logs.length, 1);
  }
});
test('activation failure is separate from an Auth error', async () => {
  const result = await simulate({failCompletion:true});
  assert.equal(result.status, 503);
  assert.match(result.body.error,/activation was not finalized/);
  assert.equal(result.logs.length, 0);
});
test('successful password change completes activation once', async () => {
  const result = await simulate();
  assert.deepEqual(result.body,{updated:true});
  assert.equal(result.status,200);
  assert.equal(result.updates,1);
  assert.equal(result.completions,1);
  assert.equal(result.logs.length,0);
});

test('first-login form and server agree on the 13-character minimum', async () => {
  const form = readFileSync(new URL('../src/components/FirstLoginPasswordChange.jsx', import.meta.url), 'utf8');
  assert.match(form, /const minPasswordLength = 13;/);
  assert.match(form, /minLength=\{temporary \? undefined : minPasswordLength\}/);
  assert.match(form, /password.length < minPasswordLength/);
  assert.doesNotMatch(form, /12–128/);
  const sample = 'T!9' + 'a'.repeat(9);
  assert.equal(sample.length,12);
  const below = await simulate({newPassword:sample});
  assert.equal(below.status,400);
  assert.match(below.body.error,/13–128/);
  assert.equal(below.updates + below.completions,0);
  const at = await simulate({newPassword:sample+'Z'});
  assert.equal(at.status,200);
  assert.equal(at.updates,1);
  assert.equal(at.completions,1);
});
