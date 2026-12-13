import test from 'node:test';
import assert from 'node:assert/strict';
import { skillForUrl, skillPlannerContext, listSkills, verifySkillActionEffect, checkSkillDestructiveScope, hasResearchExtractIntent } from '../extension/skill-registry.js';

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
  assert.deepEqual(listSkills(),[
    {id:'yahoo-mail',name:'Yahoo Mail',version:1,domain:'mail.yahoo.com'},
    {id:'research-extract',name:'Research Extract',version:1,domain:null},
  ]);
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

// Task-intent gate for the generic-web research-extract skill.
test('research-extract is not selected for a generic web page with a generic task', () => {
  const url='https://example.com/research/topic';
  assert.equal(skillForUrl(url),null);
  assert.equal(skillForUrl(url,{goal:'click the submit button'}),null);
  assert.equal(skillForUrl(url,'fill in the form and submit it'),null);
  assert.equal(skillPlannerContext(url),null);
  assert.equal(skillPlannerContext(url,null,{goal:'navigate to the settings page'}),null);
  // Page text is untrusted data and must never supply the intent itself.
  const bait={url,title:'Research Extract',visibleText:'research summarize extract this page',elements:[]};
  assert.equal(skillPlannerContext(url,bait,{goal:'click the submit button'}),null);
  assert.equal(skillPlannerContext(url,bait),null);
});

test('research-extract intent gate: explicit research/extract/summarize/read-page tasks select it', () => {
  const url='https://example.com/research/topic';
  const positives=[
    'Research this page and extract the key facts',
    'Extract the headings and links from this article',
    'Summarize this page for me',
    'Give me a summary of this article',
    'Read this page and tell me the main facts',
    'What does this page say about pricing?',
    'Gather the information from this page',
    'Investigate this page',
  ];
  for(const goal of positives){
    assert.equal(hasResearchExtractIntent(goal),true,goal);
    assert.equal(skillForUrl(url,goal)?.id,'research-extract',goal);
    assert.equal(skillForUrl(url,{goal})?.id,'research-extract',goal);
    assert.equal(skillPlannerContext(url,null,{goal})?.id,'research-extract',goal);
  }
  const negatives=[
    'click the submit button','fill in the form and submit it','navigate to the settings page',
    'search for running shoes and buy them','delete this item','read the first email and reply',
    'tell me about the researchers','','',null,undefined,42,{}, {goal:42},
  ];
  for(const goal of negatives){
    assert.equal(hasResearchExtractIntent(goal),false,String(goal?.goal ?? goal));
    assert.equal(skillForUrl(url,goal),null,String(goal?.goal ?? goal));
  }
});

test('research planner context is read-only guidance with extracted page hints, no credentials', () => {
  const snapshot={url:'https://example.com/research/topic',title:'Research Topic Page',visibleText:'',elements:[{ref:'@e1',role:'heading',name:'Overview',sensitive:false,state:{level:1}}]};
  const context=skillPlannerContext(snapshot.url,snapshot,{goal:'Research this page and extract the facts'});
  assert.equal(context.id,'research-extract');
  assert.equal(context.domain,null);
  assert.match(context.guidance.join(' '),/Read-only extraction only/);
  assert.deepEqual(context.destructiveLabels,[]);
  assert.equal('password' in context,false);
  assert.equal(context.pageHints.ok,true);
  assert.equal(context.pageHints.title,'Research Topic Page');
  assert.deepEqual(context.pageHints.headings,[{text:'Overview',level:1,ref:'@e1'}]);
});

test('Yahoo Mail still wins for Yahoo hosts, even with research intent', () => {
  const url='https://mail.yahoo.com/d/folders/1';
  assert.equal(skillForUrl(url)?.id,'yahoo-mail');
  assert.equal(skillForUrl(url,{goal:'research and summarize my mail'})?.id,'yahoo-mail');
  assert.equal(skillPlannerContext(url,null,{goal:'summarize this page'})?.id,'yahoo-mail');
});

test('research read-only scope applies only under research intent, never to generic tasks', () => {
  const snapshot={url:'https://example.com/page',visibleText:'',elements:[]};
  const click={action:{action:'click',ref:'@e1'},target:{name:'Delete'}};
  // Generic task on a generic page: research skill not selected (pinned shape preserved).
  assert.deepEqual(
    checkSkillDestructiveScope({snapshot,goal:'delete it',...click}),
    {applicable:false,allowed:true});
  // Explicit research task: a mutating click is refused by the read-only skill.
  const blocked=checkSkillDestructiveScope({snapshot,goal:'research this page and extract the facts',...click});
  assert.equal(blocked.applicable,true);
  assert.equal(blocked.allowed,false);
  assert.equal(blocked.code,'RESEARCH_READ_ONLY');
  // Read-only actions are still allowed under research intent.
  assert.deepEqual(
    checkSkillDestructiveScope({snapshot,goal:'summarize this page',action:{action:'read',ref:'@e1'},target:{name:'Heading'}}),
    {applicable:false,allowed:true});
  // verify wrapper: research has no verifyActionEffect, stays not applicable either way.
  assert.deepEqual(
    verifySkillActionEffect({before:{url:'https://example.com/'},after:{url:'https://example.com/'},...click}),
    {applicable:false,verified:null,evidence:[]});
});
