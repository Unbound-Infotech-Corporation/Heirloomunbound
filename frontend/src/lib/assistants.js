/** Named Clones under the twin. Twin stays the person. */

export const TWIN_SPEAKER = {
  clone_id: null,
  assistant_id: null,
  name: "Twin",
  slug: "twin",
  role: "The person. First-person from the vault.",
  speak_as: "twin",
  enabled: true,
};

export const MENTION_RE = /^@([A-Za-z0-9][\w-]{0,47})\b[:,]?\s*/;

export function cloneIdOf(item) {
  if (!item) return null;
  return item.clone_id || item.assistant_id || null;
}

export function parseAssistantMention(text) {
  const src = String(text || "");
  const m = src.match(MENTION_RE);
  if (!m) return { mention: null, remainder: src };
  return { mention: m[1], remainder: src.slice(m[0].length) };
}

export function slugifyAssistant(name) {
  const raw = String(name || "")
    .trim()
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, "-")
    .replace(/^-|-$/g, "");
  return raw.slice(0, 32) || "clone";
}

export function matchAssistant(clones, { assistantId, cloneId, mention } = {}) {
  const enabled = (clones || []).filter((a) => a && a.enabled !== false);
  const id = cloneId || assistantId;
  if (id) {
    return enabled.find((a) => cloneIdOf(a) === id) || null;
  }
  const key = String(mention || "").trim().toLowerCase();
  if (!key) return null;
  return (
    enabled.find((a) => {
      const slug = String(a.slug || slugifyAssistant(a.name)).toLowerCase();
      const name = String(a.name || "").trim().toLowerCase();
      const cid = String(cloneIdOf(a) || "").toLowerCase();
      return slug === key || name === key || cid === key || cid.endsWith(key);
    }) || null
  );
}

export const DEFAULT_CLONE_ICON = "gilded-bust";

export function canDeleteClone(clone) {
  return !clone?.is_default;
}

export function iconOf(clone) {
  const id = String(clone?.icon || "").trim().toLowerCase();
  if (id === "gilded-bust" || id === "bronze-mask" || id === "twin-echo") return id;
  if (id.startsWith("upload:")) return id;
  return DEFAULT_CLONE_ICON;
}

export function speakerOptions(clones) {
  const enabled = (clones || []).filter((a) => a && a.enabled !== false);
  const stored = enabled.find((a) => a.is_default);
  const rest = enabled.filter((a) => a !== stored);
  const head = stored || {
    clone_id: null,
    assistant_id: null,
    name: "Twin",
    slug: "twin",
    speak_as: "twin",
    role: TWIN_SPEAKER.role,
    icon: DEFAULT_CLONE_ICON,
  };
  return [head, ...rest];
}

export function speakerLabel(message, clones) {
  if (message?.specialist_name) return message.specialist_name;
  const sid = message?.clone_id || message?.specialist_id || message?.assistant_id;
  if (sid) {
    const found = (clones || []).find((a) => cloneIdOf(a) === sid);
    if (found) return found.name;
  }
  return "you (the twin)";
}

export const AUTONOMY_ASK = "ask";
export const AUTONOMY_ACT = "act";

export function autonomyOf(clone) {
  return String(clone?.autonomy || AUTONOMY_ASK).trim().toLowerCase() === AUTONOMY_ACT
    ? AUTONOMY_ACT
    : AUTONOMY_ASK;
}

export function abilitiesOf(clone) {
  if (!clone || !Array.isArray(clone.abilities)) return [];
  return clone.abilities.filter((id) => typeof id === "string" && id.trim());
}

/** Quiet chip for a main-bot handoff. Falls back to the older rail chip. */
export function handoffChip(handoff, message) {
  const source = handoff || message?.handoff || null;
  const chip = String(source?.chip || "").trim();
  if (chip) return chip;
  const handler = String(source?.handler || "").trim().toLowerCase();
  if (handler === "clone") {
    const name = source?.clone_name || message?.specialist_name || "Clone";
    return `Clone: ${name}`;
  }
  if (handler === "assist") return "Do";
  if (handler === "twin") return "Twin";
  return String(message?.rail_chip || "").trim();
}

export function handoffReason(handoff) {
  return String(handoff?.reason || "").trim();
}

export function isPcSpecialist(clone) {
  if (!clone) return false;
  if (String(clone.speak_as || "").toLowerCase() === "assist") return true;
  const tools = clone.tools_allowlist || [];
  return tools.some((t) =>
    ["open_on_pc", "see_screen", "run_command", "type_text", "power_action"].includes(t)
  );
}
