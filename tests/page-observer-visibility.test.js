import test from 'node:test';
import assert from 'node:assert/strict';
import { isVisible, visitInteractiveNodes, collectFrameContexts } from '../extension/page-observer.js';
import { incompleteFrameInventory } from '../extension/page-observer-core.js';

function element(style, rect = { width: 20, height: 10 }) {
  return {
    nodeType: 1,
    ownerDocument: { defaultView: { getComputedStyle: () => style } },
    getBoundingClientRect: () => rect,
  };
}

test('empty or absent computed opacity does not hide visible controls', () => {
  for (const opacity of ['', ' ', undefined, null]) {
    assert.equal(isVisible(element({ display: 'block', visibility: 'visible', opacity })), true);
  }
});

test('aria-hidden elements and descendants of aria-hidden containers are not visible controls', () => {
  const style = { display: 'block', visibility: 'visible', opacity: '1' };
  const selfHidden = {
    ...element(style),
    getAttribute: key => key === 'aria-hidden' ? 'true' : null,
  };
  assert.equal(isVisible(selfHidden), false);
  assert.equal(isVisible({
    ...element(style),
    getAttribute: key => key === 'aria-hidden' ? 'false' : null,
  }), true);
  const container = {
    tagName: 'DIV', nodeType: 1, parentElement: null,
    getAttribute: key => key === 'aria-hidden' ? 'true' : null,
  };
  const descendant = {
    ...element(style), getAttribute: () => null, parentElement: container,
  };
  assert.equal(isVisible(descendant), false);
  assert.equal(isVisible({
    ...element(style), getAttribute: () => null, parentNode: container,
  }), false);
  // aria-hidden="false" on the descendant does not unhide an ancestor-hidden subtree.
  assert.equal(isVisible({
    ...descendant,
    getAttribute: key => key === 'aria-hidden' ? 'false' : null,
  }), false);
});

test('zero opacity, display none, hidden visibility and zero geometry hide controls', () => {
  assert.equal(isVisible(element({ opacity: '0' })), false);
  assert.equal(isVisible(element({ opacity: '0.0' })), false);
  assert.equal(isVisible(element({ display: 'none', opacity: '1' })), false);
  assert.equal(isVisible(element({ visibility: 'hidden', opacity: '1' })), false);
  assert.equal(isVisible(element({ opacity: '1' }, { width: 0, height: 10 })), false);
  assert.equal(isVisible(element({ opacity: '0.5' })), true);
});

function fakeTreeDocument(count) {
  const nodes=Array.from({length:count},(_,i)=>({
    tagName:i%2===0?'BUTTON':'DIV',
    hasAttribute:()=>false,
    matches:()=>i%2===0,
  }));
  let nextCalls=0;
  return {
    documentElement:nodes[0],
    defaultView:{NodeFilter:{SHOW_ELEMENT:1}},
    createTreeWalker(){
      let cursor=0;
      return {nextNode(){nextCalls++;return nodes[++cursor]||null;}};
    },
    get nextCalls(){return nextCalls;},
    querySelectorAll(){throw new Error('unbounded selector collection must not be used');},
  };
}

test('interactive DOM walk visits at most its node budget', () => {
  const doc=fakeTreeDocument(5000);
  let matched=0;
  const result=visitInteractiveNodes(doc,'button',35,()=>{matched++;return true;});
  assert.equal(result.visited,35);
  assert.equal(matched,18);
  assert.equal(result.truncated,true);
  assert.ok(doc.nextCalls<=35);
});

test('interactive DOM walk stops immediately when the output limit is reached', () => {
  const doc=fakeTreeDocument(5000);
  let matched=0;
  const result=visitInteractiveNodes(doc,'button',500,()=>{
    matched++;
    return matched<3;
  });
  assert.equal(matched,3);
  assert.equal(result.visited,5);
  assert.equal(result.truncated,true);
  assert.ok(doc.nextCalls<10);
});

test('completed interactive DOM walk does not report truncation', () => {
  const doc=fakeTreeDocument(9);
  const result=visitInteractiveNodes(doc,'button',50,()=>true);
  assert.equal(result.visited,9);
  assert.equal(result.truncated,false);
});

test('unsupported observation documents fail closed without collecting candidates', () => {
  const result=visitInteractiveNodes(null,'button',20,()=>{throw new Error('unexpected');});
  assert.equal(result.truncated,true);
  assert.equal(result.visited,0);
});

test('plain layout nodes bypass expensive selector checks', () => {
  let matchingCalls=0;
  const plain={tagName:'DIV',hasAttribute:()=>false,matches:()=>{throw new Error('layout selector called');}};
  const button={tagName:'BUTTON',hasAttribute:()=>false,matches:()=>{matchingCalls++;return true;}};
  const role={tagName:'DIV',hasAttribute:name=>name==='role',matches:()=>{matchingCalls++;return true;}};
  const nodes=[plain,button,role];
  const doc={
    documentElement:plain,
    defaultView:{NodeFilter:{SHOW_ELEMENT:1}},
    createTreeWalker(){let index=0;return {nextNode:()=>nodes[++index]||null};},
  };
  let matched=0;
  const result=visitInteractiveNodes(doc,'button',10,()=>{matched++;return true;});
  assert.equal(result.truncated,false);
  assert.equal(result.visited,3);
  assert.equal(matchingCalls,2);
  assert.equal(matched,2);
});

test('interactive discovery skips aria-hidden controls but keeps visible siblings', () => {
  const container = {
    tagName: 'DIV', parentElement: null,
    getAttribute: key => key === 'aria-hidden' ? 'true' : null,
  };
  const hiddenSelf = {
    tagName: 'BUTTON', marker: 'hidden-self', hasAttribute: () => false,
    getAttribute: key => key === 'aria-hidden' ? 'true' : null, matches: () => true,
  };
  const hiddenDescendant = {
    tagName: 'BUTTON', marker: 'hidden-descendant', hasAttribute: () => false,
    getAttribute: () => null, parentElement: container, matches: () => true,
  };
  const closestOnly = {
    tagName: 'BUTTON', marker: 'hidden-closest', hasAttribute: () => false,
    matches: () => true,
    closest: selector => selector.includes('aria-hidden') ? container : null,
  };
  const visible = {
    tagName: 'BUTTON', marker: 'visible', hasAttribute: () => false,
    getAttribute: () => null, matches: () => true,
  };
  const nodes = [hiddenSelf, hiddenDescendant, closestOnly, visible];
  const doc = {
    documentElement: nodes[0],
    defaultView: { NodeFilter: { SHOW_ELEMENT: 1 } },
    createTreeWalker() { let index = 0; return { nextNode: () => nodes[++index] || null }; },
  };
  const found = [];
  const result = visitInteractiveNodes(doc, 'button', 20, node => { found.push(node.marker); return true; });
  assert.equal(result.truncated, false);
  assert.equal(result.visited, 4);
  assert.deepEqual(found, ['visible']);
});

test('aria-hidden ancestor check exceeding its depth bound fails closed as truncated', () => {
  let ancestor = null;
  for (let i = 0; i < 200; i += 1)
    ancestor = { tagName: 'DIV', getAttribute: () => null, parentElement: ancestor };
  const button = {
    tagName: 'BUTTON', hasAttribute: () => false, getAttribute: () => null,
    parentElement: ancestor, matches: () => true,
  };
  const doc = {
    documentElement: button,
    defaultView: { NodeFilter: { SHOW_ELEMENT: 1 } },
    createTreeWalker: () => ({ nextNode: () => null }),
  };
  let found = 0;
  const result = visitInteractiveNodes(doc, 'button', 10, () => { found += 1; return true; });
  assert.equal(found, 0);
  assert.equal(result.truncated, true);
});

test('lazy walker includes lowercase SVG/XHTML interactive tags', () => {
  const anchor={tagName:'a',hasAttribute:()=>false,matches:()=>true};
  const doc={
    documentElement:anchor,
    defaultView:{NodeFilter:{SHOW_ELEMENT:1}},
    createTreeWalker(){return {nextNode:()=>null};},
  };
  let matched=0;
  const result=visitInteractiveNodes(doc,'a[href]',4,()=>{matched++;return true;});
  assert.equal(result.truncated,false);
  assert.equal(result.visited,1);
  assert.equal(matched,1);
});

function frameTestDocument(url, children = []) {
  const doc = {
    location:{href:url},
    defaultView:{NodeFilter:{SHOW_ELEMENT:1},getComputedStyle:()=>({display:'block',visibility:'visible',opacity:'1'})},
    querySelectorAll(){throw new Error('unbounded frame selector used');},
  };
  const root={tagName:'HTML'};
  const nodes=[root,...children];
  doc.documentElement=root;
  doc.createTreeWalker=()=>{
    let index=0;
    return {nextNode:()=>nodes[++index]||null};
  };
  for(const child of children) {
    child.nodeType=1;
    child.ownerDocument=doc;
    child.getBoundingClientRect ||= ()=>({width:80,height:30});
    child.getAttribute ||= ()=>'/embedded';
  }
  return doc;
}

test('frame discovery is lazy and retains only bounded context references', () => {
  const child=frameTestDocument('https://example.com/child');
  const frames=Array.from({length:100},()=>({
    tagName:'IFRAME',contentDocument:child,
  }));
  const root=frameTestDocument('https://example.com/root',frames);
  const result=collectFrameContexts(root,20,3,200);
  assert.equal(result.contexts.length,21);
  assert.equal(result.inventory.total,20);
  assert.equal(result.inventory.sameOrigin,20);
  assert.equal(result.inventory.truncated,true);
  assert.equal(result.contexts.at(-1).path,'top/f20');
});

test('frame discovery budget stops before scanning a large page', () => {
  const leaf=frameTestDocument('https://example.com/child');
  const root=frameTestDocument('https://example.com/root',[
    ...Array.from({length:500},()=>({tagName:'DIV'})),
    {tagName:'IFRAME',contentDocument:leaf},
  ]);
  const result=collectFrameContexts(root,20,3,24);
  assert.equal(result.contexts.length,1);
  assert.equal(result.inventory.total,0);
  assert.equal(result.inventory.truncated,true);
});

test('unvisited nested same-origin frames report incomplete coverage', () => {
  const deepest=frameTestDocument('https://example.com/third');
  const child=frameTestDocument('https://example.com/second',[
    {tagName:'FRAME',contentDocument:deepest},
  ]);
  const top=frameTestDocument('https://example.com/',[
    {tagName:'IFRAME',contentDocument:child},
  ]);
  const result=collectFrameContexts(top,20,1,100);
  assert.equal(result.contexts.length,2);
  assert.equal(result.inventory.skippedDepth,1);
  assert.equal(result.inventory.total,2);
  assert.equal(result.contexts[1].path,'top/f1');
});

test('frame discovery enforces hard resource ceilings even with huge arguments', () => {
  const child=frameTestDocument('https://example.com/child');
  const frames=Array.from({length:35},()=>({tagName:'IFRAME',contentDocument:child}));
  const top=frameTestDocument('https://example.com/',frames);
  const result=collectFrameContexts(top,Infinity,Infinity,Infinity);
  assert.equal(result.inventory.total,20);
  assert.equal(result.inventory.truncated,true);
  assert.equal(result.contexts.length,21);
});

test('invisible same-origin frame is inventoried as incomplete coverage', () => {
  const child = frameTestDocument('https://example.com/child');
  const invisible = {
    tagName: 'IFRAME', contentDocument: child,
    getBoundingClientRect: () => ({ width: 0, height: 0 }),
  };
  const root = frameTestDocument('https://example.com/root', [invisible]);
  const result = collectFrameContexts(root, 20, 3, 100);
  assert.equal(result.contexts.length, 1);
  assert.equal(result.inventory.total, 1);
  assert.equal(result.inventory.sameOrigin, 1);
  assert.equal(result.inventory.opaque, 0);
  assert.equal(result.inventory.skippedInvisible, 1);
  assert.equal(incompleteFrameInventory(result.inventory), true);
});

test('visible same-origin frame is entered and not incomplete for visibility', () => {
  const child = frameTestDocument('https://example.com/child');
  const root = frameTestDocument('https://example.com/root', [
    { tagName: 'IFRAME', contentDocument: child },
  ]);
  const result = collectFrameContexts(root, 20, 3, 100);
  assert.equal(result.contexts.length, 2);
  assert.equal(result.contexts[1].path, 'top/f1');
  assert.equal(result.inventory.total, 1);
  assert.equal(result.inventory.sameOrigin, 1);
  assert.equal(result.inventory.skippedInvisible, 0);
  assert.equal(result.inventory.skippedDepth, 0);
  assert.equal(Boolean(result.inventory.truncated), false);
  assert.equal(incompleteFrameInventory(result.inventory), false);
});

test('opaque frame reporting is unchanged by invisible-frame handling', () => {
  const opaque = {
    tagName: 'IFRAME', contentDocument: null,
    getBoundingClientRect: () => ({ width: 0, height: 0 }),
  };
  const root = frameTestDocument('https://example.com/root', [opaque]);
  const result = collectFrameContexts(root, 20, 3, 100);
  assert.equal(result.contexts.length, 1);
  assert.equal(result.inventory.total, 1);
  assert.equal(result.inventory.opaque, 1);
  assert.equal(result.inventory.sameOrigin, 0);
  assert.equal(result.inventory.skippedInvisible, 0);
  assert.equal(incompleteFrameInventory(result.inventory), false);
});

test('no embedded frames reports a complete frame inventory', () => {
  const root=frameTestDocument('https://example.com/',[
    {tagName:'DIV'},{tagName:'BUTTON'},
  ]);
  const result=collectFrameContexts(root);
  assert.equal(result.inventory.total,0);
  assert.equal(Boolean(result.inventory.truncated),false);
  assert.equal(result.contexts.length,1);
});
