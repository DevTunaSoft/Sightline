import test from 'node:test';
import assert from 'node:assert/strict';
import { detectSkillBlocker } from '../extension/skill-blockers.js';

test('Yahoo CAPTCHA, MFA and login states trigger human handoff', () => {
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:'Verify you are human CAPTCHA',elements:[]})?.code,'CAPTCHA_REQUIRED');
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:'Enter verification code for two-step verification',elements:[]})?.code,'MFA_REQUIRED');
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:'Sign in Enter your password',elements:[{sensitive:true}]})?.code,'LOGIN_REQUIRED');
});
test('normal Yahoo inbox and unrelated sites do not trigger a blocker', () => {
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/d/folders/1',visibleText:'Inbox 42 messages',elements:[]}),null);
  assert.equal(detectSkillBlocker({url:'https://example.com/',visibleText:'verification code docs',elements:[]}),null);
});

test('research-extract blocker activates only with caller research intent, never by URL or page text alone', () => {
  const captcha = {
    url:'https://example.com/article',
    visibleText:'Article body discussing CAPTCHA',
    elements:[{ref:'@e1',role:'dialog',name:"Prove you're not a robot",sensitive:false}],
  };
  // No intent / generic intent: generic-web skill is not selected, so no blocker.
  assert.equal(detectSkillBlocker(captcha),null);
  assert.equal(detectSkillBlocker(captcha,'click the submit button'),null);
  assert.equal(detectSkillBlocker(captcha,{goal:'navigate to the settings page'}),null);
  // Explicit caller-supplied research intent (string or {goal}) selects it.
  assert.equal(detectSkillBlocker(captcha,'Research this page and extract the facts')?.code,'CAPTCHA_REQUIRED');
  assert.equal(detectSkillBlocker(captcha,{goal:'summarize this page'})?.code,'CAPTCHA_REQUIRED');
  // Page text alone must not supply the intent.
  const bait = {...captcha, visibleText:'research summarize extract this page', title:'Research Extract'};
  assert.equal(detectSkillBlocker(bait),null);
  assert.equal(detectSkillBlocker(bait,'click the submit button'),null);
  // Yahoo (host-owned, not intent-gated) still blocks with or without intent.
  const yahooMfa = {url:'https://mail.yahoo.com/',visibleText:'Enter verification code for two-step verification',elements:[]};
  assert.equal(detectSkillBlocker(yahooMfa)?.code,'MFA_REQUIRED');
  assert.equal(detectSkillBlocker(yahooMfa,'Research this page and extract the facts')?.code,'MFA_REQUIRED');
});

test('quoted MFA, CAPTCHA, and recovery text in mailbox content does not stop the agent', () => {
  for (const phrase of ['Your verification code is 123456', 'Please solve CAPTCHA', 'Account recovery security challenge']) {
    const snapshot = {
      url: 'https://mail.yahoo.com/d/folders/1',
      visibleText: 'Inbox conversation: ' + phrase,
      elements: [{ref:'@e1', role:'link', name:phrase}],
    };
    assert.equal(detectSkillBlocker(snapshot), null, phrase);
  }
});

test('real challenge controls remain blockers inside Yahoo mailbox routes', () => {
  const snapshot = {
    url:'https://mail.yahoo.com/d/folders/1',
    visibleText:'Inbox',
    elements:[{ref:'@e1',role:'textbox',name:'Enter verification code'}],
  };
  assert.equal(detectSkillBlocker(snapshot)?.code,'MFA_REQUIRED');
});

test('login and account-recovery pages continue to request manual handoff', () => {
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:'Account recovery required',elements:[]})?.code,'ACCOUNT_CHALLENGE');
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:'CAPTCHA prove you are human',elements:[]})?.code,'CAPTCHA_REQUIRED');
});

// F4 blocker matrix.
test('Yahoo blocker role matrix in mailbox: textbox/combobox/dialog/alert/status block; button/link ignored (pin actual)', () => {
  for (const role of ['textbox','combobox','dialog','alert','status']) {
    const snapshot={url:'https://mail.yahoo.com/d/folders/1',visibleText:'Inbox',elements:[{ref:'@e1',role,name:'Enter verification code'}]};
    assert.equal(detectSkillBlocker(snapshot)?.code,'MFA_REQUIRED',role);
  }
  // Characterization (pin actual): inside a mailbox route only
  // textbox/combobox/dialog/alert/status names are scanned, so challenge
  // text carried solely by a button/link element is ignored today. This is
  // the mail-content protection trade-off in detectBlocker, not an endorsed allow.
  for (const role of ['button','link']) {
    const snapshot={url:'https://mail.yahoo.com/d/folders/1',visibleText:'Inbox',elements:[{ref:'@e1',role,name:'Enter verification code'}]};
    assert.equal(detectSkillBlocker(snapshot),null,role);
  }
});

test('Yahoo blocker path matrix: /dashboard is not mailbox; bare /d and uppercase /D/... are mailbox', () => {
  const quoted={visibleText:'Your verification code is 123456',elements:[]};
  // /dashboard does not match /^\/d(?:\/|$)/i, so visibleText is scanned.
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/dashboard',...quoted})?.code,'MFA_REQUIRED');
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',...quoted})?.code,'MFA_REQUIRED');
  // Bare /d, /d/... and uppercase /D/... are mailbox routes: quoted mail text is ignored.
  for (const path of ['/d','/d/','/d/folders/1','/D/folders/1']) {
    assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com'+path,...quoted}),null,path);
  }
  // UI-role challenges still block on the uppercase mailbox path.
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/D/folders/1',visibleText:'Inbox',elements:[{ref:'@e1',role:'dialog',name:'Prove you’re not a robot'}]})?.code,'CAPTCHA_REQUIRED');
});

test('Yahoo blocker phrase alternatives match the actual regex list (straight and curly apostrophes)', () => {
  const cases=[
    ['CAPTCHA','CAPTCHA_REQUIRED'],
    ["prove you're not a robot",'CAPTCHA_REQUIRED'],
    ['prove you’re not a robot','CAPTCHA_REQUIRED'],
    ["verify you're human",'CAPTCHA_REQUIRED'],
    ['verify you’re human','CAPTCHA_REQUIRED'],
    ['Account recovery required','ACCOUNT_CHALLENGE'],
    ['Recover your account','ACCOUNT_CHALLENGE'],
    ['Security challenge','ACCOUNT_CHALLENGE'],
    ['Unusual activity detected','ACCOUNT_CHALLENGE'],
    ['verification code','MFA_REQUIRED'],
    ['two-step verification','MFA_REQUIRED'],
    ['two factor','MFA_REQUIRED'],
    ['2-step verification needed','MFA_REQUIRED'],
    ['one-time code','MFA_REQUIRED'],
  ];
  for (const [phrase,code] of cases) {
    assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:phrase,elements:[]})?.code,code,phrase);
  }
  // Pin actual unsupported forms: the regexes require the contraction
  // (you're, straight or curly) and the exact hyphen/space spellings above.
  for (const phrase of ['prove you are not a robot','Verify you are human','two-factor authentication','two step verification','one time code']) {
    assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:phrase,elements:[]}),null,phrase);
  }
});

test('Yahoo blocker priority: CAPTCHA > ACCOUNT > MFA > LOGIN when several phrases are present', () => {
  const sensitive=[{sensitive:true}];
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:'CAPTCHA account recovery security challenge verification code sign in password',elements:sensitive})?.code,'CAPTCHA_REQUIRED');
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:'account recovery verification code password',elements:sensitive})?.code,'ACCOUNT_CHALLENGE');
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:'verification code password',elements:sensitive})?.code,'MFA_REQUIRED');
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:'Sign in enter your password',elements:sensitive})?.code,'LOGIN_REQUIRED');
});

test('Yahoo blocker login gate requires both a sensitive element and a login phrase', () => {
  // Password text without any sensitive element does not block.
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:'Sign in Enter your password',elements:[]}),null);
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:'Sign in Enter your password',elements:[{ref:'@e1',role:'textbox',name:'Password',sensitive:false}]}),null);
  // A sensitive element without a login phrase does not block.
  assert.equal(detectSkillBlocker({url:'https://mail.yahoo.com/',visibleText:'Welcome back',elements:[{ref:'@e1',role:'textbox',name:'[REDACTED SENSITIVE FIELD]',sensitive:true}]}),null);
});

test('Yahoo blocker caps: only the first 30 scanned UI elements are considered', () => {
  const make=(count,mfaIndex)=>{
    const elements=[];
    for(let i=0;i<count;i+=1) elements.push({ref:`@e${i}`,role:'textbox',name:i===mfaIndex?'Enter verification code':`Search mail field ${i}`});
    return {url:'https://mail.yahoo.com/d/folders/1',visibleText:'Inbox',elements};
  };
  // Index 29 is the 30th scanned element and still blocks.
  assert.equal(detectSkillBlocker(make(30,29))?.code,'MFA_REQUIRED');
  // Index 30 is the 31st scanned element and is ignored (slice(0,30)).
  assert.equal(detectSkillBlocker(make(31,30)),null);
});

test('Yahoo blocker caps: element names are truncated to 160 chars before matching', () => {
  const inMailbox=name=>({url:'https://mail.yahoo.com/d/folders/1',visibleText:'Inbox',elements:[{ref:'@e1',role:'textbox',name}]});
  // Phrase fully inside the first 160 chars blocks.
  assert.equal(detectSkillBlocker(inMailbox('x'.repeat(140)+' verification code'))?.code,'MFA_REQUIRED');
  // Phrase starting after char 160 is cut off and does not block.
  assert.equal(detectSkillBlocker(inMailbox('x'.repeat(161)+' verification code')),null);
  // A phrase straddling the 160-char cut is truncated mid-word and does not block.
  assert.equal(detectSkillBlocker(inMailbox('x'.repeat(155)+' CAPTCHA')),null);
});

test('Yahoo blocker caps: visibleText is truncated to 2000 chars outside the mailbox', () => {
  const atRoot=visibleText=>({url:'https://mail.yahoo.com/',visibleText,elements:[]});
  assert.equal(detectSkillBlocker(atRoot('x'.repeat(100)+' verification code'))?.code,'MFA_REQUIRED');
  assert.equal(detectSkillBlocker(atRoot('x'.repeat(2001)+' verification code')),null);
  // A phrase straddling the 2000-char cut is truncated and does not block.
  assert.equal(detectSkillBlocker(atRoot('x'.repeat(1995)+' verification code')),null);
});
