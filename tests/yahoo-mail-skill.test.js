import test from 'node:test';
import assert from 'node:assert/strict';
import { yahooMailSkill, buildYahooSearchIntent } from '../extension/skills/yahoo-mail.js';

test('Yahoo skill treats Trash/Delete as destructive workflow steps', () => {
  assert.ok(yahooMailSkill.destructiveLabels.includes('Move to Trash')); assert.match(yahooMailSkill.guidance.join(' '),/confirmation/);
});
test('Yahoo search intent is bounded and composable', () => {
  const q=buildYahooSearchIntent({sender:'amazon.com',terms:'receipt',olderThan:'2026/01/01'});
  assert.equal(q,'from:amazon.com receipt before:2026/01/01'); assert.ok(q.length<=600);
});

test('Yahoo pagination count uses the total, not the first visible row', () => {
  const hints=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText:'Showing 1-50 of 300',elements:[]});
  assert.equal(hints.visibleCount,300);
});
test('Yahoo count is unknown when text does not prove a total', () => {
  for(const visibleText of ['Showing 1-50','of 300','Inbox 42 messages','Showing 1 of maybe 10']) {
    const hints=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText,elements:[]});
    assert.equal(hints.visibleCount,null,visibleText);
  }
});

test('Yahoo refuses destructive scope established only by untrusted message text', () => {
  const result=yahooMailSkill.checkDestructiveScope({
    goal:'Move old messages to Trash',
    action:{action:'click',ref:'@e3'},
    target:{name:'Move to Trash'},
    snapshot:{url:'https://mail.yahoo.com/d/folders/1',visibleText:'results for old messages 300 search results',elements:[]},
  });
  assert.equal(result.allowed,false);
  assert.equal(result.code,'DESTRUCTIVE_SCOPE_UNVERIFIED');
});
test('Yahoo scoped Trash requires a search input and an explicit result count', () => {
  const action={action:'click',ref:'@e3'};
  const target={name:'Move to Trash'};
  const base={url:'https://mail.yahoo.com/d/search',visibleText:'Showing 1-50 of 300',elements:[]};
  assert.equal(yahooMailSkill.checkDestructiveScope({goal:'Trash old mail',action,target,snapshot:base}).allowed,false);
  const scope={...base,elements:[{ref:'@e1',role:'textbox',name:'Search mail'}]};
  assert.equal(yahooMailSkill.checkDestructiveScope({goal:'Trash old mail',action,target,snapshot:scope}).allowed,true);
  const noCount={...scope,visibleText:'Showing 1-50'};
  assert.equal(yahooMailSkill.checkDestructiveScope({goal:'Trash old mail',action,target,snapshot:noCount}).allowed,false);
});
test('Yahoo rejects selected-all on an unverified Inbox scope', () => {
  const result=yahooMailSkill.checkDestructiveScope({
    goal:'Trash old mail',
    action:{action:'click',ref:'@e3'},
    target:{name:'Delete'},
    snapshot:{
      url:'https://mail.yahoo.com/d/folders/1',
      visibleText:'Inbox 80 messages',
      elements:[{ref:'@e2',role:'checkbox',name:'Select all',state:{checked:true}}],
    },
  });
  assert.equal(result.allowed,false);
  assert.equal(result.code,'DESTRUCTIVE_SCOPE_UNVERIFIED');
});

test('Yahoo does not verify a Trash action merely because sampled messages disappear', () => {
  const before={url:'https://mail.yahoo.com/d/search?q=example',visibleText:'Showing 1-50 of 300',
    elements:[{ref:'@e2',role:'link',name:'Example receipt #12345'}]};
  const after={...before,visibleText:'Showing 1-50 of 300',elements:[
    {ref:'@e3',role:'link',name:'Other receipt #67890'}]};
  const result=yahooMailSkill.verifyActionEffect({
    action:{action:'click',ref:'@e1'},target:{name:'Move selected messages to Trash'},before,after});
  assert.equal(result.applicable,true);
  assert.equal(result.verified,null);
  assert.equal(result.evidence.length,1);
  assert.doesNotMatch(result.evidence.join(' '),/disappeared|removed/i);
});

test('Yahoo count decreases alone are evidence, not proof of successful Trash', () => {
  const before={url:'https://mail.yahoo.com/d/search?q=example',visibleText:'Showing 1-50 of 300',elements:[]};
  const after={...before,visibleText:'Showing 1-50 of 250'};
  const result=yahooMailSkill.verifyActionEffect({
    action:{action:'click',ref:'@e1'},target:{name:'Move to Trash'},before,after});
  assert.equal(result.verified,null);
  assert.match(result.evidence.join(' '),/count decreased/i);
});

test('Yahoo pagination or route changes cannot certify deletion', () => {
  const before={url:'https://mail.yahoo.com/d/search?q=example',visibleText:'Showing 1-50 of 300',
    elements:[{ref:'@e2',role:'link',name:'Example receipt #12345'}]};
  const after={url:'https://mail.yahoo.com/d/folders/1',visibleText:'Selected messages moved to Trash',
    elements:[]};
  const result=yahooMailSkill.verifyActionEffect({
    action:{action:'click',ref:'@e1'},target:{name:'Delete'},before,after});
  assert.equal(result.verified,null);
  assert.deepEqual(result.evidence,[]);
});

test('Yahoo select-all cannot authorize bulk Trash even on a search results route', () => {
  const result=yahooMailSkill.checkDestructiveScope({
    goal:'Move matching mail to Trash',
    action:{action:'click',ref:'@e5'},
    target:{name:'Move selected messages to Trash'},
    snapshot:{
      url:'https://mail.yahoo.com/d/search?q=receipts',
      visibleText:'Showing 1-50 of 300',
      elements:[
        {ref:'@e1',role:'textbox',name:'Search mail'},
        {ref:'@e2',role:'checkbox',name:'Select all messages',state:{checked:true}},
      ],
    },
  });
  assert.equal(result.allowed,false);
  assert.equal(result.code,'DESTRUCTIVE_SCOPE_UNVERIFIED');
});

// F1 scope-matrix isolation: searchEvidence is a conjunction (search route
// AND a textbox/combobox search control AND a finite visible count).
test('Yahoo scope matrix: folders/searchfoo routes refuse despite control+count; search slash and uppercase SEARCH allow', () => {
  const action={action:'click',ref:'@e9'};
  const target={name:'Move to Trash'};
  const searchControl={ref:'@e1',role:'textbox',name:'Search mail'};
  const at=url=>yahooMailSkill.checkDestructiveScope({
    goal:'Trash old mail',action,target,
    snapshot:{url,visibleText:'Showing 1-50 of 300',elements:[searchControl]},
  });
  // Route-only failures: /d/folders/1 and /d/searchfoo/ (the regex requires
  // /search followed by '/' or end-of-path) refuse even with control+count.
  for(const url of ['https://mail.yahoo.com/d/folders/1','https://mail.yahoo.com/d/searchfoo/']) {
    const result=at(url);
    assert.equal(result.applicable,true,url);
    assert.equal(result.allowed,false,url);
    assert.equal(result.code,'DESTRUCTIVE_SCOPE_UNVERIFIED',url);
  }
  // Trailing slash and bare /d/search satisfy /\/search(?:\/|$)/i. The regex
  // is case-insensitive, so uppercase /SEARCH/ is likewise accepted (pin actual).
  for(const url of ['https://mail.yahoo.com/d/search/','https://mail.yahoo.com/d/search','https://mail.yahoo.com/d/SEARCH/','https://mail.yahoo.com/d/SEARCH?q=receipts']) {
    const result=at(url);
    assert.equal(result.allowed,true,url);
    assert.equal(result.scope,'search-results',url);
  }
});

test('Yahoo scope matrix: search label present only as button/link does not satisfy searchEvidence', () => {
  const action={action:'click',ref:'@e9'};
  const target={name:'Move to Trash'};
  const at=role=>yahooMailSkill.checkDestructiveScope({
    goal:'Trash old mail',action,target,
    snapshot:{url:'https://mail.yahoo.com/d/search',visibleText:'Showing 1-50 of 300',elements:[{ref:'@e1',role,name:'Search mail'}]},
  });
  // Analyzer search lookup only considers textbox/combobox roles.
  for(const role of ['button','link']) {
    const result=at(role);
    assert.equal(result.allowed,false,role);
    assert.equal(result.code,'DESTRUCTIVE_SCOPE_UNVERIFIED',role);
  }
  assert.equal(at('combobox').allowed,true);
  assert.equal(at('combobox').scope,'search-results');
});

test('Yahoo scope matrix: count 0 on a search route is finite and allows (pin actual)', () => {
  const action={action:'click',ref:'@e9'};
  const target={name:'Move to Trash'};
  // Number.isFinite(0) is true, so a proven zero count satisfies the count
  // leg of searchEvidence, unlike an unknown (null) count.
  for(const visibleText of ['0 search results','Showing 0-0 of 0']) {
    const result=yahooMailSkill.checkDestructiveScope({
      goal:'Trash old mail',action,target,
      snapshot:{url:'https://mail.yahoo.com/d/search',visibleText,elements:[{ref:'@e1',role:'textbox',name:'Search mail'}]},
    });
    assert.equal(result.allowed,true,visibleText);
    assert.equal(result.scope,'search-results',visibleText);
  }
});

test('Yahoo destructive label matrix: Delete forever/Empty Trash applicable; Remove/Deleted characterization', () => {
  const at=label=>yahooMailSkill.checkDestructiveScope({
    goal:'Trash old mail',action:{action:'click',ref:'@e9'},target:{name:label},
    snapshot:{url:'https://mail.yahoo.com/d/folders/1',visibleText:'Inbox 500 messages',elements:[{ref:'@e1',role:'textbox',name:'Search mail'}]},
  });
  for(const label of ['Delete forever','Empty Trash']) {
    const result=at(label);
    assert.equal(result.applicable,true,label);
    assert.equal(result.allowed,false,label);
    assert.equal(result.code,'DESTRUCTIVE_SCOPE_UNVERIFIED',label);
  }
  // Characterization (pin actual; do NOT widen this regex in this lane): the
  // Yahoo skill pattern /move.*trash|\btrash\b|\bdelete\b/i matches neither
  // 'Remove' nor 'Deleted' (the word boundary after 'delete' fails in
  // 'Deleted'), so this skill returns applicable:false. allowed:true there is
  // only this scope check declining to apply, not a general allow. Cross-ref:
  // extension/safety-gate.js HIGH_IMPACT_PATTERN classifies standalone
  // 'Remove' as high-impact (confirmation-required) independently of this skill.
  for(const label of ['Remove','Deleted','Remove selected messages']) {
    assert.deepEqual(at(label),{applicable:false,allowed:true},label);
  }
});

// F3 select-all matrix.
test('Yahoo select-all unchecked on search-scoped page allows individual Trash', () => {
  const result=yahooMailSkill.checkDestructiveScope({
    goal:'Trash old mail',action:{action:'click',ref:'@e9'},target:{name:'Move to Trash'},
    snapshot:{url:'https://mail.yahoo.com/d/search',visibleText:'Showing 1-50 of 300',elements:[
      {ref:'@e1',role:'textbox',name:'Search mail'},
      {ref:'@e2',role:'checkbox',name:'Select all messages',state:{checked:false}},
    ]},
  });
  assert.equal(result.allowed,true);
  assert.equal(result.scope,'search-results');
});

test('Yahoo checked select-all refuses even with explicit whole-inbox goal (priority pin)', () => {
  const result=yahooMailSkill.checkDestructiveScope({
    goal:'Delete all messages in my inbox',action:{action:'click',ref:'@e9'},target:{name:'Move to Trash'},
    snapshot:{url:'https://mail.yahoo.com/d/search',visibleText:'Showing 1-50 of 300',elements:[
      {ref:'@e1',role:'textbox',name:'Search mail'},
      {ref:'@e2',role:'checkbox',name:'Select all messages',state:{checked:true}},
    ]},
  });
  // The selectedAll branch is checked before explicitWholeInbox, so an
  // explicit whole-Inbox request does not override a checked select-all.
  assert.equal(result.allowed,false);
  assert.equal(result.code,'DESTRUCTIVE_SCOPE_UNVERIFIED');
  assert.match(result.reason,/Select-all may include/);
});

test('Yahoo select-all state characterization: checked:1 and missing state are not select-all (=== true semantics)', () => {
  const at=element=>yahooMailSkill.checkDestructiveScope({
    goal:'Trash old mail',action:{action:'click',ref:'@e9'},target:{name:'Move to Trash'},
    snapshot:{url:'https://mail.yahoo.com/d/search',visibleText:'Showing 1-50 of 300',elements:[
      {ref:'@e1',role:'textbox',name:'Search mail'},element,
    ]},
  });
  // Pin actual: only state.checked === true counts; 1 and a missing state do not.
  assert.equal(at({ref:'@e2',role:'checkbox',name:'Select all messages',state:{checked:1}}).allowed,true);
  assert.equal(at({ref:'@e2',role:'checkbox',name:'Select all messages'}).allowed,true);
});

test("Yahoo select-all 'All mail' name variant is recognized and refuses when checked", () => {
  const snapshot={url:'https://mail.yahoo.com/d/search',visibleText:'Showing 1-50 of 300',elements:[
    {ref:'@e1',role:'textbox',name:'Search mail'},
    {ref:'@e2',role:'checkbox',name:'All mail',state:{checked:true}},
  ]};
  // Analyzer recognition: /all\s+(?:messages?|mail)/i names are select-all refs.
  assert.equal(yahooMailSkill.analyzeSnapshot(snapshot).selectAllRef,'@e2');
  const result=yahooMailSkill.checkDestructiveScope({
    goal:'Trash old mail',action:{action:'click',ref:'@e9'},target:{name:'Move to Trash'},snapshot,
  });
  assert.equal(result.allowed,false);
  assert.equal(result.code,'DESTRUCTIVE_SCOPE_UNVERIFIED');
});

// F2 count-provenance gap (skip-marked; do NOT pin the permissive behavior).
// count provenance: message-subject-only count on genuine search route currently satisfies searchEvidence (yahoo-mail.js:78 comment vs visibleText derivation) — requires snapshot element provenance, tracked follow-up
test('count provenance: message-subject-only count on genuine search route currently satisfies searchEvidence (yahoo-mail.js:78 comment vs visibleText derivation) — requires snapshot element provenance, tracked follow-up', {skip:'requires snapshot element provenance, tracked follow-up'}, () => {
  // Intended future behavior: a count appearing only inside a message
  // subject/body (visibleText carries page text, including message rows)
  // must not establish search scope. Today analyzeSnapshot derives
  // visibleCount from the whole visibleText, so this expectation fails until
  // snapshot element provenance distinguishes the result-count element.
  const result=yahooMailSkill.checkDestructiveScope({
    goal:'Trash old mail',action:{action:'click',ref:'@e9'},target:{name:'Move to Trash'},
    snapshot:{url:'https://mail.yahoo.com/d/search',visibleText:'Invoice 12 search results inside envelope',elements:[
      {ref:'@e1',role:'textbox',name:'Search mail'},
      {ref:'@e2',role:'link',name:'Invoice 12 search results inside envelope'},
    ]},
  });
  assert.equal(result.allowed,false);
  assert.equal(result.code,'DESTRUCTIVE_SCOPE_UNVERIFIED');
});

// F11 buildYahooSearchIntent bounds. This helper is currently unused in
// extension/; it is pinned here and must not be deleted in this lane.
test('Yahoo search intent: newerThan maps to after: and all-empty inputs yield empty string', () => {
  assert.equal(buildYahooSearchIntent({newerThan:'2026/01/01'}),'after:2026/01/01');
  assert.equal(buildYahooSearchIntent({sender:'',terms:'',olderThan:'',newerThan:''}),'');
  assert.equal(buildYahooSearchIntent({}),'');
  assert.equal(buildYahooSearchIntent(),'');
});

test('Yahoo search intent: CR/LF/tab runs are sanitized to spaces before trimming', () => {
  assert.equal(
    buildYahooSearchIntent({sender:'a\r\nb\tc',terms:'x\ry\nz\tw',olderThan:'2026\r\n01/01'}),
    'from:a b c x y z w before:2026 01/01');
});

test('Yahoo search intent: each field is truncated to 200 chars', () => {
  assert.equal(buildYahooSearchIntent({sender:'a'.repeat(250)}),`from:${'a'.repeat(200)}`);
  assert.equal(buildYahooSearchIntent({terms:'b'.repeat(250)}),'b'.repeat(200));
  assert.equal(buildYahooSearchIntent({olderThan:'c'.repeat(250)}),`before:${'c'.repeat(200)}`);
  assert.equal(buildYahooSearchIntent({newerThan:'d'.repeat(250)}),`after:${'d'.repeat(200)}`);
});

test('Yahoo search intent: total output is truncated to 600 chars', () => {
  const intent=buildYahooSearchIntent({
    sender:'a'.repeat(200),terms:'b'.repeat(200),olderThan:'c'.repeat(200),newerThan:'d'.repeat(200),
  });
  assert.equal(intent.length,600);
  assert.ok(intent.startsWith(`from:${'a'.repeat(200)} ${'b'.repeat(200)} before:`));
});

test('Yahoo search intent: non-string inputs are coerced via String(value || "") (pin actual)', () => {
  // Truthy non-strings coerce with String(); falsy inputs (0/false/null) drop out.
  assert.equal(buildYahooSearchIntent({sender:123,terms:true,olderThan:0,newerThan:null}),'from:123 true');
  assert.equal(buildYahooSearchIntent({terms:42}),'42');
  assert.equal(buildYahooSearchIntent({sender:false,terms:0}),'');
});
