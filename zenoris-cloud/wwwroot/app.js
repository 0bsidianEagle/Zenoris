const hubUrl = document.getElementById("authIpInfo") ? "/chathub" : "/chatHub";

const connection = new signalR.HubConnectionBuilder()
  .withUrl(hubUrl)
  .withAutomaticReconnect()
  .build();

let currentUser = localStorage.getItem("zenoris_user") || "admin";
let activeRoom = "genel";
let activeRoomTitle = "# genel";
let replyState = null; // { id, preview }
let unreadDms = {};    // { roomId: count }
let cachedMembers = [];
let screenStream = null;
let micStream = null;
let isMuted = false;
let isDeafened = false;
let isVoiceConnected = false;
let typingTimeout = null;
let pendingDmAfterOpen = null;

function byId(id) {
  return document.getElementById(id);
}

function setTextSafe(id, value) {
  const el = byId(id);
  if (el) {
    el.textContent = value;
  }
}

function addEventSafe(id, eventName, handler) {
  const el = byId(id);
  if (el) {
    el.addEventListener(eventName, handler);
  }
}

// --- BAŞLATMA ---
async function initZenoris() {
  setTextSafe("myUsername", currentUser);
  setTextSafe("currentUserLabel", currentUser);
  setTextSafe("authIpInfo", "Sunucuya bağlanılıyor...");

  bindUiEvents();

  connection.onreconnected(async () => {
    try {
      await connection.invoke("RegisterPresence", currentUser);
      await connection.invoke("JoinRoom", activeRoom);
    } catch {
      // Sunucudaki metod adları farklıysa sessizce geç
    }
  });

  try {
    await connection.start();
    setTextSafe("authIpInfo", "Bağlantı kuruldu.");
    await connection.invoke("RegisterPresence", currentUser).catch(() => {});
    await switchRoom("genel", "# genel").catch(() => {});
  } catch (err) {
    console.warn("SignalR bağlantısı başlatılamadı:", err);
    setTextSafe("authIpInfo", "Sunucuya bağlanılamadı. Tekrar deneniyor...");
  }
}

function bindUiEvents() {
  document.querySelectorAll("#textChannelList .nav-item").forEach(el => {
    el.addEventListener("click", () => {
      switchRoom(el.dataset.room, el.dataset.title || el.textContent.trim());
    });
  });

  document.querySelectorAll("#voiceChannelList .voice-item").forEach(el => {
    el.addEventListener("click", toggleVoiceLobby);
  });

  addEventSafe("btnSendMsg", "click", sendCurrentMessage);

  const chatInput = byId("chatInput");
  if (chatInput) {
    chatInput.addEventListener("keydown", e => {
      if (e.key === "Enter") {
        e.preventDefault();
        sendCurrentMessage();
      }
    });
    chatInput.addEventListener("input", () => {
      connection.invoke("SendTyping", activeRoom).catch(() => {});
    });
  }

  addEventSafe("btnCancelReply", "click", clearReplyState);
  addEventSafe("btnToggleMute", "click", toggleMute);
  addEventSafe("btnToggleDeafen", "click", toggleDeafen);
  addEventSafe("btnShareScreen", "click", startScreenShare);
  addEventSafe("btnStopScreenShare", "click", stopScreenShare);
  addEventSafe("btnCloseProfileCard", "click", closeProfileCard);

  const popoutDmInput = byId("popoutDmInput");
  if (popoutDmInput) {
    popoutDmInput.addEventListener("keydown", e => {
      if (e.key === "Enter") {
        e.preventDefault();
        byId("btnPopoutSendDm")?.click();
      }
    });
  }

  addEventSafe("btnOpenAdmin", "click", () => {
    if (typeof window.openAdminModal === "function") {
      window.openAdminModal();
    } else if (typeof window.openAdminPanel === "function") {
      window.openAdminPanel();
    } else {
      alert("Admin paneli henüz bağlı değil.");
    }
  });
}

// --- ODA / DM GEÇİŞİ ---
async function switchRoom(roomId, title) {
  if (!roomId) return;
  activeRoom = roomId;
  activeRoomTitle = title || roomId;
  clearReplyState();

  setTextSafe("activeRoomTitle", activeRoomTitle);

  const chatInput = byId("chatInput");
  if (chatInput) {
    chatInput.placeholder = `${activeRoomTitle} alanına mesaj gönder...`;
  }

  if (unreadDms[roomId]) {
    delete unreadDms[roomId];
    updateDmBadge(roomId, 0);
  }

  document.querySelectorAll(".nav-item[data-room]").forEach(el => {
    el.classList.toggle("active", el.dataset.room === roomId);
  });

  await connection.invoke("JoinRoom", roomId).catch(() => {});
}

// --- ÖZEL MESAJ (DM) ---
async function startDirectMessage(targetUser, initialMessage = null) {
  if (!targetUser || targetUser.toLowerCase() === currentUser.toLowerCase()) return;
  pendingDmAfterOpen = initialMessage ? initialMessage.trim() : null;
  await connection.invoke("OpenDirectMessage", targetUser).catch(() => {});
}

connection.on("DmOpened", async ({ roomId, targetUser, history }) => {
  ensureDmSidebarItem(roomId, targetUser);
  activeRoom = roomId;
  activeRoomTitle = `@ ${targetUser}`;
  clearReplyState();

  setTextSafe("activeRoomTitle", activeRoomTitle);

  const chatInput = byId("chatInput");
  if (chatInput) {
    chatInput.placeholder = `@${targetUser} kişisine özel mesaj gönder...`;
  }

  document.querySelectorAll(".nav-item[data-room]").forEach(el => {
    el.classList.toggle("active", el.dataset.room === roomId);
  });

  renderHistory(history || []);

  if (pendingDmAfterOpen) {
    const msgToSend = pendingDmAfterOpen;
    pendingDmAfterOpen = null;
    await connection.invoke("SendMessage", roomId, msgToSend, null, null).catch(() => {});
  }
});

connection.on("NewDmNotification", ({ from, roomId }) => {
  ensureDmSidebarItem(roomId, from);
  if (activeRoom !== roomId) {
    unreadDms[roomId] = (unreadDms[roomId] || 0) + 1;
    updateDmBadge(roomId, unreadDms[roomId]);
  }
});

function ensureDmSidebarItem(roomId, targetUser) {
  const list = byId("dmList");
  if (!list || list.querySelector(`[data-room="${roomId}"]`)) return;

  const item = document.createElement("div");
  item.className = "nav-item";
  item.dataset.room = roomId;
  item.innerHTML = `<span>@ ${escapeHtml(targetUser)}</span><span class="unread-badge hidden">0</span>`;
  item.addEventListener("click", () => switchRoom(roomId, `@ ${targetUser}`));
  list.appendChild(item);
}

function updateDmBadge(roomId, count) {
  const badge = document.querySelector(`#dmList [data-room="${roomId}"] .unread-badge`);
  if (!badge) return;
  badge.textContent = count;
  badge.classList.toggle("hidden", count <= 0);
}

// --- MESAJ LİSTELEME, YANITLAMA, TEPKİ VE @ETİKETLEME ---
connection.on("LoadRoomHistory", (roomId, messages) => {
  if (roomId === activeRoom) renderHistory(messages || []);
});

connection.on("ReceiveMessage", (msg) => {
  if (msg && msg.roomId === activeRoom) appendMessage(msg);
});

connection.on("ReactionUpdated", ({ roomId, messageId, reactions }) => {
  if (roomId !== activeRoom) return;
  const bar = document.querySelector(`[data-msg-id="${messageId}"] .reactions-bar`);
  if (bar) bar.innerHTML = buildReactionsHtml(messageId, reactions || {});
});

function renderHistory(messages) {
  const box = byId("messageList");
  if (!box) return;
  box.innerHTML = "";
  messages.forEach(m => appendMessage(m, false));
  box.scrollTop = box.scrollHeight;
}

function appendMessage(msg, shouldScroll = true) {
  const box = byId("messageList");
  if (!box) return;

  const isMentioned = String(msg.content || "").toLowerCase().includes(`@${currentUser.toLowerCase()}`);

  const row = document.createElement("div");
  row.className = `msg-row ${isMentioned ? "mentioned" : ""}`;
  row.dataset.msgId = msg.id;

  const replyHtml = msg.replyPreview
    ? `<div class="msg-reply-ref">↳ ${escapeHtml(msg.replyPreview)}</div>`
    : "";

  const safeSenderJs = escapeJsSingle(msg.sender);
  const safeContentJs = escapeJsSingle(msg.content);

  row.innerHTML = `
    ${replyHtml}
    <div class="msg-meta">
      <span class="msg-author" onclick="openProfileCard('${safeSenderJs}')">${escapeHtml(msg.sender)}</span>
      <span class="msg-time">${escapeHtml(msg.createdAt || "")}</span>
    </div>
    <div class="msg-body">${formatMentions(escapeHtml(msg.content))}</div>
    <div class="reactions-bar">${buildReactionsHtml(msg.id, msg.reactions || {})}</div>
    <div class="msg-actions">
      <button type="button" onclick="setReply(${msg.id}, '${safeSenderJs}', '${safeContentJs}')" title="Yanıtla">↩️</button>
      <button type="button" onclick="react(${msg.id}, '👍')" title="Beğen">👍</button>
      <button type="button" onclick="react(${msg.id}, '❤️')" title="Kalp">❤️</button>
      <button type="button" onclick="react(${msg.id}, '😂')" title="Gülmek">😂</button>
    </div>
  `;

  box.appendChild(row);
  if (shouldScroll) {
    box.scrollTop = box.scrollHeight;
  }
}

function buildReactionsHtml(msgId, reactions) {
  return Object.entries(reactions).map(([emoji, users]) => {
    const list = Array.isArray(users) ? users : [];
    const mine = list.includes(currentUser) ? "mine" : "";
    return `<span class="reaction-pill ${mine}" onclick="react(${msgId}, '${escapeJsSingle(emoji)}')">${escapeHtml(emoji)} ${list.length}</span>`;
  }).join("");
}

async function react(messageId, emoji) {
  await connection.invoke("ToggleReaction", activeRoom, messageId, emoji).catch(() => {});
}

function setReply(id, sender, text) {
  replyState = {
    id,
    preview: `${sender}: ${String(text || "").slice(0, 50)}`
  };
  setTextSafe("replyBarText", `Yanıtlanıyor → ${replyState.preview}`);
  byId("replyBar")?.classList.remove("hidden");
  byId("chatInput")?.focus();
}

function clearReplyState() {
  replyState = null;
  byId("replyBar")?.classList.add("hidden");
  setTextSafe("replyBarText", "");
}

// --- YAZIYOR GÖSTERGESİ VE MESAJ GÖNDERİMİ ---
connection.on("UserTyping", ({ roomId, username }) => {
  if (roomId !== activeRoom) return;
  const bar = byId("typingIndicator");
  if (!bar) return;
  bar.textContent = `${username} yazıyor...`;
  clearTimeout(typingTimeout);
  typingTimeout = setTimeout(() => {
    bar.textContent = "";
  }, 2200);
});

async function sendCurrentMessage() {
  const input = byId("chatInput");
  if (!input) return;
  const text = input.value.trim();
  if (!text) return;

  await connection.invoke(
    "SendMessage",
    activeRoom,
    text,
    replyState ? replyState.id : null,
    replyState ? replyState.preview : null
  ).catch(() => {});

  input.value = "";
  clearReplyState();
}

// --- SAĞ ÜYE LİSTESİ VE PROFİL KARTI ---
connection.on("UpdateMemberList", (members) => {
  cachedMembers = Array.isArray(members) ? members : [];
  const container = byId("memberListContainer");
  if (!container) return;

  const online = cachedMembers.filter(m => m.isOnline);
  const offline = cachedMembers.filter(m => !m.isOnline);

  container.innerHTML = `
    <div class="section-title">ÇEVRİMİÇİ — ${online.length}</div>
    ${online.map(renderMemberRow).join("")}
    <div class="section-title">ÇEVRİMDIŞI — ${offline.length}</div>
    ${offline.map(renderMemberRow).join("")}
  `;
});

function renderMemberRow(m) {
  const safeNameJs = escapeJsSingle(m.username);
  return `
    <div class="member-item ${m.isOnline ? "" : "offline"}" onclick="openProfileCard('${safeNameJs}')">
      <div class="avatar-wrap">
        <img src="${escapeHtml(m.avatarUrl || "/default-avatar.png")}" alt="" onerror="this.style.display='none'" />
        <span class="status-dot ${m.isOnline ? "online" : "offline"}"></span>
      </div>
      <div>
        <div style="font-size:14px;font-weight:600;">${escapeHtml(m.username)}</div>
        <div style="font-size:11px;color:#949ba4;">${escapeHtml(m.roleName || "Üye")}</div>
      </div>
    </div>`;
}

function openProfileCard(username) {
  const user = cachedMembers.find(m => m.username.toLowerCase() === String(username).toLowerCase());
  const displayName = user ? user.username : username;

  const avatarEl = byId("popoutAvatar");
  if (avatarEl) {
    avatarEl.style.display = "";
    avatarEl.src = (user && user.avatarUrl) || "/default-avatar.png";
  }

  setTextSafe("popoutUsername", displayName);
  setTextSafe("popoutRole", (user && user.roleName) || "Üye");
  setTextSafe("popoutBio", (user && user.bio) || "Henüz biyografi eklenmemiş.");

  const dmInput = byId("popoutDmInput");
  const sendBtn = byId("btnPopoutSendDm");
  if (dmInput) dmInput.value = "";

  byId("userProfileCard")?.classList.remove("hidden");

  if (sendBtn) {
    sendBtn.onclick = async () => {
      const quickMsg = dmInput ? dmInput.value.trim() : "";
      if (dmInput) dmInput.value = "";
      closeProfileCard();
      await startDirectMessage(displayName, quickMsg || null);
    };
  }
}

function closeProfileCard() {
  byId("userProfileCard")?.classList.add("hidden");
}

// --- SESLİ KANAL, MİKROFON VE KONUŞAN KİŞİ HALKASI ---
async function toggleVoiceLobby() {
  const badge = byId("voiceStatusBadge");
  if (!isVoiceConnected) {
    try {
      micStream = await navigator.mediaDevices.getUserMedia({ audio: true, video: false });
      await connection.invoke("JoinRoom", "lobby").catch(() => {});
      attachSpeakingDetector(micStream, "myAvatarWrap");
      isVoiceConnected = true;
      if (badge) {
        badge.textContent = "Bağlı";
        badge.classList.add("connected");
      }
    } catch (err) {
      console.warn("Mikrofon erişimi başarısız:", err);
    }
  } else {
    if (micStream) {
      micStream.getTracks().forEach(t => t.stop());
      micStream = null;
    }
    byId("myAvatarWrap")?.classList.remove("speaking");
    isVoiceConnected = false;
    if (badge) {
      badge.textContent = "Bağlı değil";
      badge.classList.remove("connected");
    }
  }
}

function toggleMute() {
  isMuted = !isMuted;
  if (micStream) {
    micStream.getAudioTracks().forEach(t => { t.enabled = !isMuted; });
  }
  byId("btnToggleMute")?.classList.toggle("muted-state", isMuted);
}

function toggleDeafen() {
  isDeafened = !isDeafened;
  document.querySelectorAll("audio").forEach(a => { a.muted = isDeafened; });
  byId("btnToggleDeafen")?.classList.toggle("muted-state", isDeafened);
}

function attachSpeakingDetector(stream, avatarElementId) {
  const AudioCtx = window.AudioContext || window.webkitAudioContext;
  if (!AudioCtx) return;

  const audioCtx = new AudioCtx();
  const analyser = audioCtx.createAnalyser();
  const source = audioCtx.createMediaStreamSource(stream);
  source.connect(analyser);
  analyser.fftSize = 256;
  const data = new Uint8Array(analyser.frequencyBinCount);

  setInterval(() => {
    const el = byId(avatarElementId);
    if (!el || isMuted || !isVoiceConnected) {
      if (el) el.classList.remove("speaking");
      return;
    }
    analyser.getByteFrequencyData(data);
    const volume = data.reduce((a, b) => a + b, 0) / data.length;
    el.classList.toggle("speaking", volume > 18);
  }, 120);
}

// --- EKRAN PAYLAŞIMI ---
async function startScreenShare() {
  try {
    screenStream = await navigator.mediaDevices.getDisplayMedia({ video: true, audio: true });
    const videoEl = byId("screenShareVideo");
    if (videoEl) videoEl.srcObject = screenStream;
    byId("screenShareContainer")?.classList.remove("hidden");
    byId("btnShareScreen")?.classList.add("active-state");

    await connection.invoke("NotifyScreenShareState", "lobby", true).catch(() => {});
    screenStream.getVideoTracks()[0].onended = stopScreenShare;
  } catch (err) {
    console.warn("Ekran paylaşımı başlatılamadı:", err);
  }
}

async function stopScreenShare() {
  if (screenStream) {
    screenStream.getTracks().forEach(t => t.stop());
    screenStream = null;
  }
  const videoEl = byId("screenShareVideo");
  if (videoEl) videoEl.srcObject = null;
  byId("screenShareContainer")?.classList.add("hidden");
  byId("btnShareScreen")?.classList.remove("active-state");
  await connection.invoke("NotifyScreenShareState", "lobby", false).catch(() => {});
}

connection.on("PeerScreenShareChanged", ({ username, isSharing }) => {
  const banner = byId("screenShareBanner");
  if (!banner) return;
  if (isSharing) {
    banner.textContent = `🖥️ ${username} ekran paylaşıyor`;
    banner.classList.remove("hidden");
  } else {
    banner.textContent = "";
    banner.classList.add("hidden");
  }
});

// --- YARDIMCILAR ---
function formatMentions(text) {
  return text.replace(
    /(@[a-zA-Z0-9_ğüşıöçĞÜŞİÖÇ]+)/g,
    '<strong style="color:#dee0fc;background:rgba(88,101,242,0.35);padding:0 3px;border-radius:3px;">$1</strong>'
  );
}

function escapeHtml(str) {
  return String(str ?? "").replace(/[&<>"']/g, s => ({
    "&": "&amp;",
    "<": "&lt;",
    ">": "&gt;",
    '"': "&quot;",
    "'": "&#39;"
  }[s]));
}

function escapeJsSingle(str) {
  return String(str ?? "")
    .replace(/\\/g, "\\\\")
    .replace(/'/g, "\\'")
    .replace(/\r?\n/g, " ");
}

if (document.readyState === "loading") {
  document.addEventListener("DOMContentLoaded", initZenoris);
} else {
  initZenoris();
}
