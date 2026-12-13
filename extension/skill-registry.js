import { yahooMailSkill } from './skills/yahoo-mail.js';
import { researchExtractSkill } from './skills/research-extract.js';

// Host-owned skills come first: a Yahoo Mail URL is always Yahoo Mail, even
// when the task also asks to research or summarize it.
const SKILLS = Object.freeze([yahooMailSkill, researchExtractSkill]);

// Task-intent gate for the generic-web research skill. URL scope alone must
// never select it: research-extract matches() accepts almost every http(s)
// page, so selecting by URL would hijack planner context (and its read-only
// destructive-scope refusal) for every generic task on every page. Intent is
// read ONLY from caller-supplied task text (a goal string, or an options
// object with goal/task/intent) -- never from page text, title, or elements,
// which are untrusted data a page could use to trigger the skill itself.
// Missing or ambiguous intent fails closed (the skill is not selected).
const RESEARCH_INTENT_PATTERN =
  /\bresearch(?:ed|ing)?\b|\bextract(?:s|ed|ing|ion)?\b|\bsummar(?:ise|ised|ising|ize|ized|izing|y)\b|\binvestigat(?:e|ed|ing|ion)\b|\bread\s+(?:this\s+|the\s+)?(?:page|article|webpage|website|post|site)\b|\bwhat\s+(?:does|is)\s+(?:this|the)\s+(?:page|article|webpage)\s+(?:say|about)\b|\bpage\s+facts?\b|\b(?:gather|collect)\s+(?:the\s+)?(?:facts?|information|info)\b|\bkey\s+(?:facts?|points?|takeaways?)\s+(?:from|about)\b/i;

function taskTextFrom(value) {
  if (typeof value === 'string') return value.slice(0, 2000);
  if (value && typeof value === 'object' && !Array.isArray(value)) {
    for (const key of ['goal', 'task', 'intent']) {
      if (typeof value[key] === 'string') return value[key].slice(0, 2000);
    }
  }
  return '';
}

export function hasResearchExtractIntent(value) {
  return RESEARCH_INTENT_PATTERN.test(taskTextFrom(value));
}

function skillMatchesTask(skill, taskOrOptions) {
  // Only the generic-web research skill is intent-gated; host-owned skills
  // (Yahoo) keep their existing URL-only selection.
  if (skill.id === researchExtractSkill.id) return hasResearchExtractIntent(taskOrOptions);
  return true;
}

export function skillForUrl(value, taskOrOptions = null) {
  let url;
  try { url = new URL(String(value || '')); } catch { return null; }
  return SKILLS.find(skill => skill.matches(url) && skillMatchesTask(skill, taskOrOptions)) || null;
}

export function skillPlannerContext(value, snapshot = null, taskOrOptions = null) {
  const skill = skillForUrl(value, taskOrOptions);
  if (!skill) return null;
  return {
    id: skill.id,
    name: skill.name,
    version: skill.version,
    domain: skill.domain,
    guidance: skill.guidance.slice(0, 20),
    destructiveLabels: skill.destructiveLabels.slice(0, 20),
    pageHints: typeof skill.analyzeSnapshot === 'function' ? skill.analyzeSnapshot(snapshot) : null,
  };
}

export function listSkills() {
  return SKILLS.map(({ id, name, version, domain }) => ({ id, name, version, domain }));
}

export function verifySkillActionEffect({ before, after, action, target, goal, task } = {}) {
  const skill = skillForUrl(before?.url || after?.url, goal ?? task ?? null);
  if (!skill || typeof skill.verifyActionEffect !== 'function') {
    return { applicable: false, verified: null, evidence: [] };
  }
  return skill.verifyActionEffect({ before, after, action, target });
}

export function checkSkillDestructiveScope({ snapshot, goal, action, target } = {}) {
  const skill = skillForUrl(snapshot?.url, goal ?? null);
  if (!skill || typeof skill.checkDestructiveScope !== 'function') {
    return { applicable: false, allowed: true };
  }
  return skill.checkDestructiveScope({ snapshot, goal, action, target });
}
