// Which CollabIQ address the Companion talks to, and whether Chrome must be asked for access to it first.
// localhost and *.valuepulse.ai are granted at install (manifest host_permissions); any other address is an optional
// host permission that Chrome asks the person to allow once, when they click Connect.

const BUILT_IN = [/^https?:\/\/localhost$/i, /^https:\/\/([a-z0-9-]+\.)*valuepulse\.ai$/i];

/** "collab.example.com/api/" → { server: "https://collab.example.com/api", origin, pattern }, or { error } */
export function parseServer(input) {
  let text = String(input || "").trim();
  if (!text) return { error: "Enter your CollabIQ address." };
  if (!/^[a-z][a-z0-9+.-]*:\/\//i.test(text)) text = "https://" + text;
  let url;
  try {
    url = new URL(text);
  } catch {
    return { error: "That isn't a web address." };
  }
  if (url.protocol != "https:" && url.protocol != "http:") return { error: "The address must start with https:// or http://." };
  if (url.username || url.password) return { error: "Leave the user name and password out of the address." };
  const path = url.pathname.replace(/\/+$/, "");
  // Chrome's site access is per host (any port), so the pattern leaves the port out
  return { server: url.origin + path, origin: url.origin, pattern: `${url.protocol}//${url.hostname}/*` };
}

/** true when Chrome must ask the person before the Companion can reach this address */
export function needsPermission(origin) {
  const u = new URL(origin);
  return !BUILT_IN.some((r) => r.test(`${u.protocol}//${u.hostname}`));
}
