import { skillForUrl } from './skill-registry.js';

export function detectSkillBlocker(snapshot, taskOrOptions = null) {
  if (!snapshot || typeof snapshot !== 'object') return null;
  const skill = skillForUrl(snapshot.url, taskOrOptions);
  if (!skill || typeof skill.detectBlocker !== 'function') return null;
  return skill.detectBlocker(snapshot);
}
