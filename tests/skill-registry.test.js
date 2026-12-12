import test from 'node:test';
import assert from 'node:assert/strict';
import { skillForUrl, skillPlannerContext, listSkills, verifySkillActionEffect, checkSkillDestructiveScope } from '../extension/skill-registry.js';

test('Yahoo Mail skill is scoped only to Yahoo Mail host', () => {
  assert.equal(skillForUrl('https://mail.yahoo.com/d/folders/1')?.id,'yahoo-mail');
  assert.equal(skillForUrl('https://example.com/?next=mail.yahoo.com'),null);
  assert.equal(skillForUrl('https://evilmail.yahoo.com'),null);
});
test('planner context is compact and contains no credentials', () => {
  const context=skillPlannerContext('https://mail.yahoo.com/d/folders/1');
  assert.equal(context.id,'yahoo-mail'); assert.match(context.guidance.join(' '),/Never request/); assert.equal('password' in context,false);
});
test('skill registry exposes stable metadata only', () => {
  assert.deepEqual(listSkills(),[{id:'yahoo-mail',name:'Yahoo Mail',version:1,domain:'mail.yahoo.com'}]);
});

// F9 host matrix.
test('Yahoo host matrix: subdomain, http scheme, and uppercase host match', () => {
  // isYahooMailHost accepts mail.yahoo.com and any *.mail.yahoo.com subdomain.
  assert.equal(skillForUrl('https://x.mail.yahoo.com/d/folders/1')?.id,'yahoo-mail');
  assert.equal(skillForUrl('https://sub.x.mail.yahoo.com/d/folders/1')?.id,'yahoo-mail');
  // matches() allows both http: and https:.
  assert.equal(skillForUrl('http://mail.yahoo.com/d/folders/1')?.id,'yahoo-mail');
  // URL parsing lowercases the host (and isYahooMailHost lowercases too).
  assert.equal(skillForUrl('https://MAIL.YAHOO.COM/d/folders/1')?.id,'yahoo-mail');
});

test('Yahoo host matrix: userinfo trick and lookalike hosts do not match', () => {
  // Here mail.yahoo.com is the username; the real host is evil.com.
  assert.equal(skillForUrl('https://mail.yahoo.com@evil.com/d/folders/1'),null);
  assert.equal(skillForUrl('https://mail.yahoo.com.evil.com/'),null);
  assert.equal(skillForUrl('https://evilmail.yahoo.com/'),null);
});

test('Yahoo host matrix: invalid/null URLs return null from skillForUrl', () => {
  for(const value of ['not a url','',null,undefined,':::']) {
    assert.equal(skillForUrl(value),null,String(value));
  }
});

test('skill wrappers fall back for non-Yahoo/invalid URLs (pin actual shapes)', () => {
  const trash={action:{action:'click',ref:'@e1'},target:{name:'Delete'}};
  // verifySkillActionEffect: no matching skill -> not applicable, unverified.
  assert.deepEqual(
    verifySkillActionEffect({before:{url:'https://example.com/'},after:{url:'https://example.com/'},...trash}),
    {applicable:false,verified:null,evidence:[]});
  assert.deepEqual(
    verifySkillActionEffect({before:{url:'::::'},after:null,...trash}),
    {applicable:false,verified:null,evidence:[]});
  assert.deepEqual(
    verifySkillActionEffect({before:null,after:null,...trash}),
    {applicable:false,verified:null,evidence:[]});
  assert.deepEqual(verifySkillActionEffect({}),{applicable:false,verified:null,evidence:[]});
  // checkSkillDestructiveScope: no matching skill -> not applicable, allowed
  // by this wrapper (any other gate, e.g. safety-gate confirmation, is separate).
  assert.deepEqual(
    checkSkillDestructiveScope({snapshot:{url:'https://example.com/',visibleText:'',elements:[]},goal:'delete it',...trash}),
    {applicable:false,allowed:true});
  assert.deepEqual(
    checkSkillDestructiveScope({snapshot:{url:'not a url'},goal:'delete it',...trash}),
    {applicable:false,allowed:true});
  assert.deepEqual(
    checkSkillDestructiveScope({snapshot:null,goal:'delete it',...trash}),
    {applicable:false,allowed:true});
  assert.deepEqual(checkSkillDestructiveScope({}),{applicable:false,allowed:true});
});
