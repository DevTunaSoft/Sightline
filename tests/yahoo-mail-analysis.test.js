import test from 'node:test';
import assert from 'node:assert/strict';
import { yahooMailSkill } from '../extension/skills/yahoo-mail.js';
import { skillPlannerContext } from '../extension/skill-registry.js';

test('Yahoo snapshot analyzer deterministically identifies core mail controls and count', () => {
  const snapshot = {
    url: 'https://mail.yahoo.com/d/search/name=amazon',
    visibleText: 'Search results: Showing 1-327 of 327',
    elements: [
      { ref: '@e1', role: 'textbox', name: 'Search mail', sensitive: false },
      { ref: '@e2', role: 'checkbox', name: 'Select all messages', sensitive: false },
      { ref: '@e3', role: 'button', name: 'Move selected messages to Trash', sensitive: false },
      { ref: '@e4', role: 'link', name: 'Amazon.com Your order has shipped yesterday', sensitive: false },
      { ref: '@e5', role: 'link', name: 'Amazon receipt for order 12345', sensitive: false },
    ],
  };
  const analysis = yahooMailSkill.analyzeSnapshot(snapshot);
  assert.equal(analysis.searchRef, '@e1');
  assert.equal(analysis.selectAllRef, '@e2');
  assert.deepEqual(analysis.trashRefs, ['@e3']);
  assert.equal(analysis.visibleCount, 327);
  assert.equal(analysis.messageSamples.length, 2);
  assert.equal(analysis.messageSamples[0].ref, '@e4');
});

test('Yahoo planner context includes bounded deterministic page hints', () => {
  const snapshot = {
    url: 'https://mail.yahoo.com/d/folders/1',
    visibleText: 'Showing 1-42 of 42 messages',
    elements: [{ ref: '@e1', role: 'textbox', name: 'Search mail', sensitive: false }],
  };
  const context = skillPlannerContext(snapshot.url, snapshot);
  assert.equal(context.pageHints.searchRef, '@e1');
  assert.equal(context.pageHints.visibleCount, 42);
  assert.ok(context.pageHints.messageSamples.length <= 5);
});

test('Yahoo analyzer never samples sensitive fields or navigation chrome', () => {
  const analysis = yahooMailSkill.analyzeSnapshot({
    url: 'https://mail.yahoo.com/',
    visibleText: 'Inbox',
    elements: [
      { ref: '@e1', role: 'textbox', name: 'Password', sensitive: true },
      { ref: '@e2', role: 'link', name: 'Inbox 99', sensitive: false },
      { ref: '@e3', role: 'link', name: 'Real subject from sender', sensitive: false },
    ],
  });
  assert.deepEqual(analysis.messageSamples, [{ ref: '@e3', role: 'link', name: 'Real subject from sender' }]);
});


test('Yahoo Trash verification records count decrease as evidence but verified remains null despite success-signal text', () => {
  const before={url:'https://mail.yahoo.com/d/search',visibleText:'Showing 1-12 of 12',elements:[
    {ref:'@e1',role:'button',name:'Move selected messages to Trash',sensitive:false},
    {ref:'@e2',role:'link',name:'Amazon order shipped yesterday',sensitive:false},
  ]};
  const after={url:before.url,visibleText:'Showing 1-10 of 10. Selected messages moved to Trash.',elements:[]};
  const result=yahooMailSkill.verifyActionEffect({action:{action:'click',ref:'@e1'},target:before.elements[0],before,after});
  assert.equal(result.applicable,true);
  // Free-text success lines are untrusted and cannot certify deletion; only the count is evidence here.
  assert.equal(result.verified,null);
  assert.ok(result.evidence.some(item=>/count decreased/.test(item)));
});

test('Yahoo Trash verification remains inconclusive when only unrelated state changed', () => {
  const before={url:'https://mail.yahoo.com/d/search',visibleText:'Showing 1-12 of 12',elements:[{ref:'@e1',role:'button',name:'Move selected messages to Trash',sensitive:false}]};
  const after={url:before.url,visibleText:'Showing 1-12 of 12',elements:[{ref:'@e9',role:'button',name:'Move selected messages to Trash',sensitive:false}]};
  const result=yahooMailSkill.verifyActionEffect({action:{action:'click',ref:'@e1'},target:before.elements[0],before,after});
  assert.equal(result.applicable,true);
  assert.equal(result.verified,null);
});


test('Yahoo analyzer exposes visible advanced-search controls without inventing syntax', () => {
  const snapshot={
    url:'https://mail.yahoo.com/d/search',
    visibleText:'Advanced search',
    elements:[
      {ref:'@e1',role:'button',name:'Advanced Search',sensitive:false},
      {ref:'@e2',role:'textbox',name:'From',sensitive:false},
      {ref:'@e3',role:'textbox',name:'Subject',sensitive:false},
      {ref:'@e4',role:'button',name:'Date range',sensitive:false},
      {ref:'@e5',role:'textbox',name:'Search mail',sensitive:false},
    ],
  };
  const analysis=yahooMailSkill.analyzeSnapshot(snapshot);
  assert.equal(analysis.searchRef,'@e5');
  assert.equal(analysis.advancedSearchRef,'@e1');
  assert.equal(analysis.fromFieldRef,'@e2');
  assert.equal(analysis.subjectFieldRef,'@e3');
  assert.deepEqual(analysis.dateControlRefs,['@e4']);
  assert.match(yahooMailSkill.guidance.join(' '),/Do not invent Yahoo search operator syntax/);
});


test('Yahoo destructive scope blocks unfiltered inbox Trash unless whole Inbox is explicit', () => {
  const snapshot={
    url:'https://mail.yahoo.com/d/folders/1',
    visibleText:'Inbox 500 messages',
    elements:[{ref:'@e1',role:'button',name:'Move selected messages to Trash',sensitive:false}],
  };
  const action={action:'click',ref:'@e1'};
  const target=snapshot.elements[0];
  const scoped=yahooMailSkill.checkDestructiveScope({goal:'Delete old Amazon emails',snapshot,action,target});
  assert.equal(scoped.allowed,false);
  assert.equal(scoped.code,'DESTRUCTIVE_SCOPE_UNVERIFIED');

  const explicit=yahooMailSkill.checkDestructiveScope({goal:'Delete all messages in my inbox',snapshot,action,target});
  assert.equal(explicit.allowed,true);
  assert.equal(explicit.scope,'explicit-whole-inbox');
});

test('Yahoo destructive scope accepts visible search-result state', () => {
  const snapshot={
    url:'https://mail.yahoo.com/d/search/name=amazon',
    visibleText:'Search results: Showing 1-12 of 12',
    elements:[{ref:'@e1',role:'button',name:'Move selected messages to Trash',sensitive:false},{ref:'@e0',role:'textbox',name:'Search mail',sensitive:false}],
  };
  const result=yahooMailSkill.checkDestructiveScope({
    goal:'Delete old Amazon emails',snapshot,action:{action:'click',ref:'@e1'},target:snapshot.elements[0]
  });
  assert.equal(result.allowed,true);
  assert.equal(result.scope,'search-results');
});

// F6 verify edges: verified stays null and no evidence is manufactured.
test('Yahoo verification: count increase on same search URL yields verified:null and no evidence', () => {
  const before={url:'https://mail.yahoo.com/d/search?q=example',visibleText:'Showing 1-50 of 300',elements:[]};
  const after={url:before.url,visibleText:'Showing 1-50 of 400',elements:[]};
  const result=yahooMailSkill.verifyActionEffect({action:{action:'click',ref:'@e1'},target:{name:'Move to Trash'},before,after});
  assert.equal(result.applicable,true);
  assert.equal(result.verified,null);
  assert.deepEqual(result.evidence,[]);
});

test('Yahoo verification: changed search query URL is not sameSearch, count drop yields no evidence', () => {
  const before={url:'https://mail.yahoo.com/d/search?q=example',visibleText:'Showing 1-50 of 300',elements:[]};
  const after={url:'https://mail.yahoo.com/d/search?q=other',visibleText:'Showing 1-50 of 250',elements:[]};
  const result=yahooMailSkill.verifyActionEffect({action:{action:'click',ref:'@e1'},target:{name:'Move to Trash'},before,after});
  assert.equal(result.applicable,true);
  assert.equal(result.verified,null);
  assert.deepEqual(result.evidence,[]);
});

test('Yahoo verification: count drop on identical non-search URL yields no evidence', () => {
  const before={url:'https://mail.yahoo.com/d/folders/1',visibleText:'Showing 1-50 of 300',elements:[]};
  const after={url:before.url,visibleText:'Showing 1-50 of 250',elements:[]};
  const result=yahooMailSkill.verifyActionEffect({action:{action:'click',ref:'@e1'},target:{name:'Move to Trash'},before,after});
  assert.equal(result.applicable,true);
  assert.equal(result.verified,null);
  assert.deepEqual(result.evidence,[]);
});

test('Yahoo verification: null before/after snapshots yield verified:null without throwing', () => {
  const result=yahooMailSkill.verifyActionEffect({action:{action:'click',ref:'@e1'},target:{name:'Move to Trash'},before:null,after:null});
  assert.equal(result.applicable,true);
  assert.equal(result.verified,null);
  assert.deepEqual(result.evidence,[]);
  assert.equal(result.before.visibleCount,null);
  assert.equal(result.after.visibleCount,null);
});

// F7 count formats (direct analyzer).
test('Yahoo analyzer: en-dash range Showing 1–50 of 300 parses total 300', () => {
  const hints=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText:'Showing 1–50 of 300',elements:[]});
  assert.equal(hints.visibleCount,300);
});

test("Yahoo analyzer: '12 search results' and '1 search result' counts parse directly", () => {
  for(const [visibleText,expected] of [['12 search results',12],['1 search result',1]]) {
    const hints=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText,elements:[]});
    assert.equal(hints.visibleCount,expected,visibleText);
  }
});

test('Yahoo analyzer: Showing total takes priority over results count regardless of order', () => {
  for(const visibleText of ['12 search results Showing 1-50 of 300','Showing 1-50 of 300 12 search results']) {
    const hints=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText,elements:[]});
    assert.equal(hints.visibleCount,300,visibleText);
  }
});

test('Yahoo analyzer: comma counts pin actual fragment parsing (1 and 0, surprising)', () => {
  // Pin actual, not endorsed: the \d{1,7} patterns have no comma handling, so
  // 'Showing 1-50 of 1,000' captures '1' before the comma, and
  // '1,000 search results' captures '000' (Number 0) after the comma.
  const showing=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText:'Showing 1-50 of 1,000',elements:[]});
  assert.equal(showing.visibleCount,1);
  const results=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText:'1,000 search results',elements:[]});
  assert.equal(results.visibleCount,0);
});

test('Yahoo analyzer: 8-digit totals exceed \\d{1,7} and stay unknown (null); 7-digit boundary parses', () => {
  for(const visibleText of ['Showing 1-50 of 12345678','12345678 search results']) {
    const hints=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText,elements:[]});
    assert.equal(hints.visibleCount,null,visibleText);
  }
  for(const visibleText of ['Showing 1-50 of 1234567','1234567 search results']) {
    const hints=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText,elements:[]});
    assert.equal(hints.visibleCount,1234567,visibleText);
  }
});

// F8 analyzer preview bounds.
test('Yahoo analyzer preview: six message candidates are capped at five samples', () => {
  const elements=[1,2,3,4,5,6].map(i=>({ref:`@e${i}`,role:'link',name:`Alpha message number ${i} synthetic`,sensitive:false}));
  const analysis=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText:'',elements});
  assert.equal(analysis.messageSamples.length,5);
  assert.deepEqual(analysis.messageSamples.map(item=>item.ref),['@e1','@e2','@e3','@e4','@e5']);
});

test('Yahoo analyzer preview: dedupe is case-insensitive and keeps the first ref/casing', () => {
  const analysis=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText:'',elements:[
    {ref:'@e1',role:'link',name:'Amazon order shipped yesterday',sensitive:false},
    {ref:'@e2',role:'link',name:'AMAZON ORDER SHIPPED YESTERDAY',sensitive:false},
    {ref:'@e3',role:'link',name:'amazon order shipped yesterday',sensitive:false},
  ]});
  assert.deepEqual(analysis.messageSamples,[{ref:'@e1',role:'link',name:'Amazon order shipped yesterday'}]);
});

test('Yahoo analyzer preview: names under 8 chars or over 240 chars are skipped', () => {
  const analysis=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText:'',elements:[
    {ref:'@e1',role:'link',name:'1234567',sensitive:false},
    {ref:'@e2',role:'link',name:'12345678',sensitive:false},
    {ref:'@e3',role:'link',name:'x'.repeat(240),sensitive:false},
    {ref:'@e4',role:'link',name:'y'.repeat(241),sensitive:false},
  ]});
  assert.deepEqual(analysis.messageSamples.map(item=>item.ref),['@e2','@e3']);
});

test('Yahoo analyzer preview: sample names are truncated to 180 chars', () => {
  const analysis=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText:'',elements:[
    {ref:'@e1',role:'link',name:'z'.repeat(200),sensitive:false},
  ]});
  assert.equal(analysis.messageSamples.length,1);
  assert.equal(analysis.messageSamples[0].name.length,180);
  assert.equal(analysis.messageSamples[0].name,'z'.repeat(180));
});

test('Yahoo analyzer preview: ref-less first search element is skipped by firstRef', () => {
  const analysis=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText:'',elements:[
    {role:'textbox',name:'Search mail',sensitive:false},
    {ref:'@e9',role:'textbox',name:'Search mail',sensitive:false},
  ]});
  assert.equal(analysis.searchRef,'@e9');
});

test("Yahoo analyzer: combobox search/from roles and 'Subject contains' variant are recognized", () => {
  const analysis=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText:'',elements:[
    {ref:'@e1',role:'combobox',name:'Search mail',sensitive:false},
    {ref:'@e2',role:'combobox',name:'From',sensitive:false},
    {ref:'@e3',role:'combobox',name:'Subject contains',sensitive:false},
  ]});
  assert.equal(analysis.searchRef,'@e1');
  assert.equal(analysis.fromFieldRef,'@e2');
  assert.equal(analysis.subjectFieldRef,'@e3');
  const textboxSubject=yahooMailSkill.analyzeSnapshot({url:'https://mail.yahoo.com/d/search',visibleText:'',elements:[
    {ref:'@e4',role:'textbox',name:'Subject contains',sensitive:false},
  ]});
  assert.equal(textboxSubject.subjectFieldRef,'@e4');
});
