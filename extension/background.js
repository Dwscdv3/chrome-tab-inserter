const WS_URL = "ws://127.0.0.1:17325/";
const KEEPALIVE_ALARM = "tab-inserter-keepalive";

let socket = null;
let reconnectTimer = null;
let pingTimer = null;

function log(...args) {
  console.log("[TabInserter]", ...args);
}

function connect() {
  if (socket && (socket.readyState === WebSocket.OPEN || socket.readyState === WebSocket.CONNECTING)) {
    return;
  }

  try {
    const ws = new WebSocket(WS_URL);
    socket = ws;

    ws.onopen = () => {
      log("Connected to overlay bridge");
      startPing();
      safeSend({ type: "hello", version: "0.1.0" });
    };

    ws.onmessage = async (event) => {
      try {
        const msg = JSON.parse(event.data);
        if (msg.type === "insert_tab") {
          const result = await handleInsertTab(msg);
          safeSend({ type: "insert_result", requestId: msg.requestId, ...result });
        } else if (msg.type === "pong") {
          // keepalive ack
        }
      } catch (err) {
        log("Message handling error:", err);
      }
    };

    ws.onerror = () => {
      // onclose will handle reconnect
    };

    ws.onclose = () => {
      if (socket === ws) {
        socket = null;
      }
      stopPing();
      scheduleReconnect();
    };
  } catch (err) {
    log("WebSocket init failed:", err);
    scheduleReconnect();
  }
}

function safeSend(obj) {
  if (socket && socket.readyState === WebSocket.OPEN) {
    try {
      socket.send(JSON.stringify(obj));
    } catch (_) {
      // ignore send errors on closing socket
    }
  }
}

function startPing() {
  stopPing();
  pingTimer = setInterval(() => {
    safeSend({ type: "ping", ts: Date.now() });
  }, 20000);
}

function stopPing() {
  if (pingTimer) {
    clearInterval(pingTimer);
    pingTimer = null;
  }
}

function scheduleReconnect() {
  if (reconnectTimer) return;
  reconnectTimer = setTimeout(() => {
    reconnectTimer = null;
    connect();
  }, 3000);
}

function normalizeText(s) {
  if (!s) return "";
  return s.replace(/\s+/g, " ").trim();
}

/**
 * Score how well a Chrome tab.title matches a UIA TabItem Name.
 * Chrome UIA Name is typically: "<tab.title>" or "<tab.title> - <localized status/group suffix>"
 */
function scoreTitleMatch(tabTitle, uiaName) {
  const t = normalizeText(tabTitle);
  const u = normalizeText(uiaName);
  if (!t || !u) return 0;
  if (u === t) return 100;
  if (u.startsWith(t + " - ")) return 90;
  if (u.startsWith(t)) return 75;
  // Fallback: sometimes Chrome truncates or replaces special whitespace
  if (t.length >= 6 && u.includes(t)) return 50;
  return 0;
}

function stripChromeWindowSuffix(winTitle) {
  if (!winTitle) return "";
  return normalizeText(winTitle).replace(/\s*-\s*Google Chrome.*$/i, "").trim();
}

async function resolveTargetWindow(windowTitle) {
  const windows = await chrome.windows.getAll({ populate: true, windowTypes: ["normal"] });
  if (windows.length === 0) return null;
  if (windows.length === 1) return windows[0];

  const strippedWinTitle = stripChromeWindowSuffix(windowTitle);
  let bestWin = null;
  let bestScore = -1;

  for (const w of windows) {
    let score = 0;
    if (w.focused) score += 20;
    const activeTab = (w.tabs || []).find((t) => t.active);
    if (activeTab && strippedWinTitle) {
      const s = scoreTitleMatch(activeTab.title, strippedWinTitle);
      score += s;
    }
    if (score > bestScore) {
      bestScore = score;
      bestWin = w;
    }
  }
  return bestWin || windows[0];
}

async function handleInsertTab(msg) {
  const {
    windowTitle = "",
    beforeTitle = "",
    afterTitle = "",
    prev2Title = "",
    next2Title = "",
    activate = true
  } = msg;

  const targetWin = await resolveTargetWindow(windowTitle);
  if (!targetWin || !targetWin.tabs || targetWin.tabs.length === 0) {
    return { ok: false, error: "No Chrome normal window found" };
  }

  const tabs = [...targetWin.tabs].sort((a, b) => a.index - b.index);

  let bestIndex = -1;
  let bestPair = null;
  let bestScore = 0;

  // 1. Primary: match adjacent pair (tabs[i], tabs[i+1])
  for (let i = 0; i < tabs.length - 1; i++) {
    const sBefore = scoreTitleMatch(tabs[i].title, beforeTitle);
    const sAfter = scoreTitleMatch(tabs[i + 1].title, afterTitle);
    if (sBefore === 0 || sAfter === 0) continue;

    let score = sBefore + sAfter;
    if (prev2Title && i - 1 >= 0) {
      score += Math.floor(scoreTitleMatch(tabs[i - 1].title, prev2Title) * 0.35);
    }
    if (next2Title && i + 2 < tabs.length) {
      score += Math.floor(scoreTitleMatch(tabs[i + 2].title, next2Title) * 0.35);
    }

    if (score > bestScore) {
      bestScore = score;
      bestIndex = tabs[i].index + 1;
      bestPair = { before: tabs[i], after: tabs[i + 1] };
    }
  }

  // 2. Fallback: what if a collapsed group sits between beforeTab and afterTab in tab indices,
  // or one of the titles changed slightly mid-hover? Match beforeTitle alone.
  if (bestIndex === -1 && beforeTitle) {
    let bestBeforeScore = 0;
    for (let i = 0; i < tabs.length; i++) {
      const s = scoreTitleMatch(tabs[i].title, beforeTitle);
      if (s > bestBeforeScore) {
        bestBeforeScore = s;
        bestIndex = tabs[i].index + 1;
        bestPair = { before: tabs[i], after: tabs[i + 1] || null };
      }
    }
  }

  if (bestIndex === -1 && afterTitle) {
    let bestAfterScore = 0;
    for (let i = 0; i < tabs.length; i++) {
      const s = scoreTitleMatch(tabs[i].title, afterTitle);
      if (s > bestAfterScore) {
        bestAfterScore = s;
        bestIndex = tabs[i].index;
        bestPair = { before: tabs[i - 1] || null, after: tabs[i] };
      }
    }
  }

  if (bestIndex === -1) {
    return { ok: false, error: "Could not match adjacent tabs" };
  }

  // Pinned tabs constraint: unpinned tab cannot be placed before pinned tabs
  const pinnedCount = tabs.filter((t) => t.pinned).length;
  const insertPinned =
    bestPair && bestPair.before && bestPair.before.pinned && bestPair.after && bestPair.after.pinned;

  const finalIndex = insertPinned ? bestIndex : Math.max(bestIndex, pinnedCount);

  const created = await chrome.tabs.create({
    windowId: targetWin.id,
    index: finalIndex,
    pinned: Boolean(insertPinned),
    active: Boolean(activate)
  });

  // Preserve Tab Group if both neighbors belong to the exact same group
  const TAB_GROUP_ID_NONE = chrome.tabGroups?.TAB_GROUP_ID_NONE ?? -1;
  const beforeGroup = bestPair?.before?.groupId ?? TAB_GROUP_ID_NONE;
  const afterGroup = bestPair?.after?.groupId ?? TAB_GROUP_ID_NONE;

  if (beforeGroup !== TAB_GROUP_ID_NONE && beforeGroup === afterGroup) {
    try {
      await chrome.tabs.group({ tabIds: [created.id], groupId: beforeGroup });
    } catch (err) {
      log("Failed to group new tab:", err);
    }
  } else if (created.groupId !== undefined && created.groupId !== TAB_GROUP_ID_NONE) {
    // Ensure we don't accidentally stay inside a group at a group boundary
    try {
      await chrome.tabs.ungroup([created.id]);
    } catch (_) {
      // ignore
    }
  }

  log(`Inserted tab id=${created.id} at index=${created.index}`);
  return { ok: true, tabId: created.id, index: created.index };
}

// Notify overlay whenever tabs change so UIA cache refreshes promptly
let changeNotifyTimer = null;
function notifyTabsChanged() {
  if (changeNotifyTimer) clearTimeout(changeNotifyTimer);
  changeNotifyTimer = setTimeout(() => {
    changeNotifyTimer = null;
    safeSend({ type: "tabs_changed" });
  }, 120);
}

chrome.tabs.onCreated.addListener(notifyTabsChanged);
chrome.tabs.onRemoved.addListener(notifyTabsChanged);
chrome.tabs.onMoved.addListener(notifyTabsChanged);
chrome.tabs.onAttached.addListener(notifyTabsChanged);
chrome.tabs.onDetached.addListener(notifyTabsChanged);
chrome.tabs.onUpdated.addListener((_tabId, changeInfo) => {
  if (changeInfo.title || changeInfo.pinned !== undefined || changeInfo.groupId !== undefined) {
    notifyTabsChanged();
  }
});
if (chrome.tabGroups) {
  chrome.tabGroups.onUpdated.addListener(notifyTabsChanged);
  chrome.tabGroups.onMoved.addListener(notifyTabsChanged);
}

// Keep service worker waking up to maintain connection to local overlay
chrome.alarms.create(KEEPALIVE_ALARM, { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === KEEPALIVE_ALARM) {
    connect();
  }
});

chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);

connect();
