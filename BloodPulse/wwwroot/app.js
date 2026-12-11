const SESSION_STORAGE_KEY = "bloodpulse_session_v2";
const KYZYLORDA_CENTER = [44.842, 65.504];
const KYZYLORDA_ZOOM = 13;

const COMPATIBILITY_MAP = {
  "O-": ["O-"],
  "O+": ["O+", "O-"],
  "A-": ["A-", "O-"],
  "A+": ["A+", "A-", "O+", "O-"],
  "B-": ["B-", "O-"],
  "B+": ["B+", "B-", "O+", "O-"],
  "AB-": ["AB-", "A-", "B-", "O-"],
  "AB+": ["AB+", "AB-", "A+", "A-", "B+", "B-", "O+", "O-"],
};

const state = {
  session: null,
  filter: "all",
  historyFilter: "all",
  requests: [],
  donors: [],
  donations: [],
  stats: null,
  myAlerts: [],
  dgMap: null,
  dgMarkers: new Map(),
};

const URGENCY_LABELS = {
  Critical: "CRITICAL",
  Urgent: "URGENT",
  Planned: "PLANNED",
};

const STATUS_LABELS = {
  OnTheWay: "В пути",
  Arrived: "На месте",
  Completed: "Сдал кровь",
  Cancelled: "Отменил",
};

// --- Session ---
function loadStoredSession() {
  try {
    const raw = localStorage.getItem(SESSION_STORAGE_KEY);
    return raw ? JSON.parse(raw) : null;
  } catch {
    return null;
  }
}

function saveSession(session) {
  state.session = session;
  if (session) {
    localStorage.setItem(SESSION_STORAGE_KEY, JSON.stringify(session));
  } else {
    localStorage.removeItem(SESSION_STORAGE_KEY);
  }
}

function applySessionUI() {
  const overlay = document.getElementById("auth-overlay");
  const nameEl = document.getElementById("session-display-name");
  const publishAsEl = document.getElementById("hospital-publish-as");

  if (!state.session) {
    overlay.classList.remove("hidden");
    nameEl.textContent = "Гость";
    document.body.classList.remove("role-hospital");
    document.body.classList.add("role-volunteer");
    return;
  }

  overlay.classList.add("hidden");
  const isHospital = state.session.role === "hospital";
  document.body.classList.remove("role-volunteer", "role-hospital");
  document.body.classList.add(isHospital ? "role-hospital" : "role-volunteer");

  if (isHospital) {
    nameEl.textContent = `Врач • ${state.session.displayName}`;
    if (publishAsEl) {
      publishAsEl.textContent = `От имени: ${state.session.displayName} • после публикации откроется список подходящих доноров из базы`;
    }
  } else {
    const bgTag = state.session.bloodGroup ? ` (${state.session.bloodGroup})` : "";
    nameEl.textContent = `${state.session.displayName}${bgTag}`;
  }
}

// --- API ---
async function apiFetch(url, options = {}) {
  const headers = { "Content-Type": "application/json", ...(options.headers || {}) };
  if (state.session?.token) {
    headers["Authorization"] = `Bearer ${state.session.token}`;
  }

  const res = await fetch(url, { ...options, headers });
  const data = await res.json().catch(() => ({}));

  if (res.status === 401 && !url.startsWith("/api/auth/")) {
    saveSession(null);
    applySessionUI();
    throw new Error(data.error || "Сессия истекла. Войдите снова.");
  }

  if (!res.ok) {
    throw new Error(data.error || `Ошибка (${res.status})`);
  }
  return data;
}

// --- Toast ---
function showToast(message, type = "info") {
  const container = document.getElementById("toast-container");
  const el = document.createElement("div");
  el.className = `toast toast-${type}`;
  el.textContent = message;
  container.appendChild(el);

  setTimeout(() => {
    el.style.opacity = "0";
    el.style.transition = "opacity 0.2s ease";
    setTimeout(() => el.remove(), 220);
  }, 3200);
}

// --- Helpers ---
function escapeHtml(str) {
  return String(str ?? "")
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&#39;");
}

function setDefaultDonorDate() {
  const input = document.getElementById("donor-last-date");
  if (!input) return;
  const d = new Date();
  d.setDate(d.getDate() - 90);
  input.value = d.toISOString().split("T")[0];
}

function get2GisRouteUrl(req) {
  return `https://2gis.kz/kyzylorda/geo/${req.longitude},${req.latitude}`;
}

function isDonorCompatibleWithRecipient(donorGroup, recipientGroup) {
  const allowed = COMPATIBILITY_MAP[recipientGroup] || [];
  return allowed.includes(donorGroup);
}

// --- 2GIS Map (Kyzylorda) ---
function init2GisMap() {
  const container = document.getElementById("kyzylorda-2gis-map");
  if (!container) return;

  if (typeof window.DG === "undefined") {
    container.innerHTML = `
      <div style="display:flex;align-items:center;justify-content:center;height:100%;color:#64748B;font-size:0.88rem;">
        Карта 2ГИС временно недоступна • <a href="https://2gis.kz/kyzylorda" target="_blank" rel="noopener" style="margin-left:6px;color:#0284C7;">Открыть 2ГИС Кызылорда ↗</a>
      </div>
    `;
    return;
  }

  window.DG.then(() => {
    state.dgMap = window.DG.map("kyzylorda-2gis-map", {
      center: KYZYLORDA_CENTER,
      zoom: KYZYLORDA_ZOOM,
      fullscreenControl: false,
    });
    render2GisMarkers();
  });
}

function render2GisMarkers() {
  if (!state.dgMap || typeof window.DG === "undefined") return;

  state.dgMarkers.forEach((m) => m.remove());
  state.dgMarkers.clear();

  state.requests.forEach((req) => {
    const pinType = req.status === "Fulfilled" ? "Fulfilled" : req.urgency;
    const icon = window.DG.divIcon({
      className: "",
      iconSize: [36, 36],
      iconAnchor: [18, 18],
      popupAnchor: [0, -18],
      html: `<div class="dg-blood-pin dg-pin-${escapeHtml(pinType)}">${escapeHtml(req.bloodGroup)}</div>`,
    });

    const isOpen = req.status === "Open";
    const popupHtml = `
      <div class="dg-popup-content">
        <div class="dg-popup-title">${escapeHtml(req.hospitalName)}</div>
        <div class="dg-popup-meta">
          Группа ${escapeHtml(req.bloodGroup)} • ${escapeHtml(req.hospitalAddress)}
        </div>
        <div class="dg-popup-actions">
          ${isOpen ? `<button type="button" class="dg-popup-btn" onclick="window.openDispatchFromMap(${req.id})">Я поеду</button>` : ""}
          <a class="dg-popup-link" href="${get2GisRouteUrl(req)}" target="_blank" rel="noopener noreferrer">Маршрут 2ГИС ↗</a>
        </div>
      </div>
    `;

    const marker = window.DG.marker([req.latitude, req.longitude], { icon })
      .addTo(state.dgMap)
      .bindPopup(popupHtml);

    state.dgMarkers.set(req.id, marker);
  });
}

function focusRequestOnMap(requestId) {
  const req = state.requests.find((r) => r.id === requestId);
  if (!req) return;

  document.getElementById("map-section")?.scrollIntoView({ behavior: "smooth", block: "center" });
  if (state.dgMap) {
    state.dgMap.setView([req.latitude, req.longitude], 15);
    const marker = state.dgMarkers.get(requestId);
    if (marker) setTimeout(() => marker.openPopup(), 220);
  }
}

window.openDispatchFromMap = (id) => openDispatchModal(id);

// --- Refresh Data ---
async function refreshAll() {
  try {
    const promises = [
      apiFetch("/api/requests"),
      apiFetch("/api/donors"),
      apiFetch("/api/stats"),
      apiFetch("/api/donations"),
    ];
    if (state.session?.token && state.session.role === "volunteer") {
      promises.push(apiFetch("/api/notifications/my").catch(() => []));
    }

    const [requests, donors, stats, donations, myAlerts] = await Promise.all(promises);

    state.requests = requests;
    state.donors = donors;
    state.stats = stats;
    state.donations = donations || [];
    state.myAlerts = myAlerts || [];

    renderStats();
    renderVolunteerAlertBanner();
    renderRequests();
    renderDonationHistory();
    renderDonors();
    render2GisMarkers();
  } catch (err) {
    showToast(err.message, "error");
  }
}

function formatDonationDateTime(isoStr) {
  try {
    const d = new Date(isoStr);
    return d.toLocaleString("ru-RU", {
      day: "2-digit",
      month: "2-digit",
      year: "numeric",
      hour: "2-digit",
      minute: "2-digit",
    });
  } catch {
    return isoStr;
  }
}

function renderDonationHistory() {
  const container = document.getElementById("donation-history-list");
  if (!container) return;

  const mineBtn = document.getElementById("history-mine-btn");
  if (mineBtn) {
    const showMineTab = state.session?.role === "volunteer" && state.session?.donorId;
    mineBtn.classList.toggle("hidden", !showMineTab);
    if (!showMineTab && state.historyFilter === "mine") {
      state.historyFilter = "all";
    }
  }

  const list =
    state.historyFilter === "mine" && state.session?.donorId
      ? state.donations.filter((rec) => rec.donorId === state.session.donorId)
      : state.donations;

  if (list.length === 0) {
    container.innerHTML = `<div class="empty-state">Записей о сдаче крови пока нет</div>`;
    return;
  }

  container.innerHTML = list
    .map(
      (rec) => `
      <div class="history-row">
        <div>
          <div class="donor-row-name">${escapeHtml(rec.donorName)}</div>
          <div class="donor-row-sub">${escapeHtml(rec.donorPhone)}</div>
        </div>
        <div class="history-blood-pill">
          Группа ${escapeHtml(rec.bloodGroup)}
          <span class="history-vol">• ${rec.volumeMl} мл</span>
        </div>
        <div>
          <div class="donor-row-name">${escapeHtml(rec.hospitalName)}</div>
          <div class="donor-row-sub">Подтвердил: ${escapeHtml(rec.confirmedBy)}</div>
        </div>
        <div class="history-date">
          Сдал: ${escapeHtml(formatDonationDateTime(rec.donatedAt))}
        </div>
      </div>
    `
    )
    .join("");
}

// --- Personal Alert Banner for Logged-In Volunteer ---
function renderVolunteerAlertBanner() {
  const banner = document.getElementById("volunteer-alert-banner");
  if (!banner) return;

  if (!state.session || state.session.role !== "volunteer" || !state.session.bloodGroup) {
    banner.classList.add("hidden");
    return;
  }

  const myGroup = state.session.bloodGroup;
  const matchingOpen = state.requests.filter(
    (r) => r.status === "Open" && isDonorCompatibleWithRecipient(myGroup, r.bloodGroup)
  );

  if (matchingOpen.length === 0) {
    banner.classList.add("hidden");
    return;
  }

  const topReq = matchingOpen[0];
  banner.classList.remove("hidden");
  banner.innerHTML = `
    <span>
      Для вашей группы крови <strong>${escapeHtml(myGroup)}</strong> есть активный сбор:
      <strong>${escapeHtml(topReq.hospitalName)}</strong> (нужна ${escapeHtml(topReq.bloodGroup)})
    </span>
    <button type="button" class="btn-status btn-status-primary" id="banner-respond-btn" data-id="${topReq.id}">
      Откликнуться
    </button>
  `;
}

// --- Render Stats ---
function renderStats() {
  if (!state.stats) return;
  document.getElementById("stat-active").textContent = state.stats.activeRequests;
  document.getElementById("stat-critical").textContent = state.stats.criticalRequests;
  document.getElementById("stat-ontheway").textContent = state.stats.volunteersOnTheWay;
  document.getElementById("stat-eligible").textContent = state.stats.eligibleDonors;
}

function getFilteredRequests() {
  return state.requests.filter((req) => {
    if (state.filter === "all") return true;
    if (state.filter === "Open" || state.filter === "Fulfilled") {
      return req.status === state.filter;
    }
    return req.urgency === state.filter && req.status === "Open";
  });
}

// --- Render Clean Volunteer Tracker ---
function renderTracker(req) {
  const responses = req.responses || [];
  const isHospital = state.session?.role === "hospital";

  if (responses.length === 0) {
    return `
      <div class="tracker-wrap">
        <div class="tracker-empty-line">Пока нет выехавших волонтёров</div>
      </div>
    `;
  }

  const rowsHtml = responses
    .map((resp) => {
      const isInactive = resp.status === "Completed" || resp.status === "Cancelled";
      const isOnTheWay = resp.status === "OnTheWay";
      const statusText = STATUS_LABELS[resp.status] || resp.status;
      const cleanNote = (resp.note || "").trim();

      let controlsHtml = "";
      if (resp.status === "OnTheWay") {
        controlsHtml = `
          <div class="tracker-controls">
            <button type="button" class="btn-status" data-action="status" data-id="${resp.id}" data-status="Arrived">На месте</button>
            ${
              isHospital
                ? `<button type="button" class="btn-status btn-status-primary" data-action="status" data-id="${resp.id}" data-status="Completed">Сдал</button>`
                : ""
            }
            <button type="button" class="btn-status btn-status-muted" data-action="status" data-id="${resp.id}" data-status="Cancelled">Отмена</button>
          </div>
        `;
      } else if (resp.status === "Arrived") {
        controlsHtml = `
          <div class="tracker-controls">
            ${
              isHospital
                ? `<button type="button" class="btn-status btn-status-primary" data-action="status" data-id="${resp.id}" data-status="Completed">Сдал</button>`
                : ""
            }
            <button type="button" class="btn-status btn-status-muted" data-action="status" data-id="${resp.id}" data-status="Cancelled">Отмена</button>
          </div>
        `;
      }

      const sublineText = isInactive
        ? `${escapeHtml(resp.donorPhone)}`
        : `Буду через ${resp.estimatedArrivalMinutes} мин • <a href="tel:${escapeHtml(resp.donorPhone)}">${escapeHtml(resp.donorPhone)}</a>`;

      return `
        <div class="tracker-row ${isInactive ? "is-inactive" : ""}">
          <div class="tracker-row-main">
            <div class="tracker-person">
              <span class="tracker-name">${escapeHtml(resp.donorName)}</span>
              <span class="tracker-blood">${escapeHtml(resp.donorBloodGroup)}</span>
            </div>
            <span class="tracker-status st-${escapeHtml(resp.status)}">
              ${isOnTheWay ? `<span class="pulse-dot" aria-hidden="true"></span>` : ""}
              ${escapeHtml(statusText)}
            </span>
          </div>

          <div class="tracker-subline">${sublineText}</div>

          ${cleanNote && !isInactive ? `<div class="tracker-note-inline">${escapeHtml(cleanNote)}</div>` : ""}

          ${controlsHtml}
        </div>
      `;
    })
    .join("");

  return `
    <div class="tracker-wrap">
      <div class="tracker-rows">${rowsHtml}</div>
    </div>
  `;
}

// --- Render Request Cards ---
function renderRequests() {
  const container = document.getElementById("requests-list");
  const list = getFilteredRequests();
  const isHospital = state.session?.role === "hospital";

  if (list.length === 0) {
    container.innerHTML = `<div class="empty-state">Заявок нет</div>`;
    return;
  }

  container.innerHTML = list
    .map((req) => {
      const isOpen = req.status === "Open";
      const responses = req.responses || [];
      const completedCount = responses.filter((r) => r.status === "Completed").length;
      const totalGoal = Math.max(1, completedCount + req.neededDonors);
      const pct = Math.min(100, Math.round((completedCount / totalGoal) * 100));

      const urgencyTag = isOpen
        ? `<span class="urgency-tag urgency-${escapeHtml(req.urgency)}">${escapeHtml(URGENCY_LABELS[req.urgency] || req.urgency)}</span>`
        : `<span class="urgency-tag urgency-Fulfilled">ЗАКРЫТО</span>`;

      const announcementHtml = req.announcement
        ? `<p class="req-announcement">${escapeHtml(req.announcement)}</p>`
        : "";

      const primaryActionHtml = !isOpen
        ? `<span class="muted-sub">Кровь собрана</span>`
        : isHospital
        ? `<button type="button" class="btn btn-subtle" data-action="open-broadcast" data-id="${req.id}">Написать донорам из базы</button>`
        : `<button type="button" class="btn btn-primary" data-action="open-dispatch" data-id="${req.id}">Я поеду</button>`;

      return `
        <article class="request-card status-${escapeHtml(req.status)}">
          <div class="req-header">
            <div class="blood-badge">${escapeHtml(req.bloodGroup)}</div>

            <div class="req-header-body">
              <div class="req-title-line">
                <h3>${escapeHtml(req.hospitalName)}</h3>
                ${urgencyTag}
              </div>
              <button type="button" class="req-address-btn" data-action="focus-map" data-id="${req.id}" title="Показать на карте 2ГИС">
                ${escapeHtml(req.hospitalAddress)}
              </button>
              ${announcementHtml}
            </div>
          </div>

          <div class="req-progress">
            <div class="req-progress-text">
              <span>Собрано <strong>${completedCount} из ${totalGoal}</strong></span>
              <span>${isOpen ? `Нужно ещё: ${req.neededDonors}` : "Сбор завершён"}</span>
            </div>
            <div class="req-progress-bar">
              <div class="req-progress-fill" style="width: ${pct}%"></div>
            </div>
          </div>

          <div class="req-actions">
            ${primaryActionHtml}
            <a class="doctor-phone-link" href="tel:${escapeHtml(req.contactPhone)}" data-action="copy-phone" data-phone="${escapeHtml(req.contactPhone)}">
              Телефон врача: ${escapeHtml(req.contactPhone)}
            </a>
          </div>

          ${renderTracker(req)}
        </article>
      `;
    })
    .join("");
}

// --- Render Donors ---
function renderDonors() {
  const container = document.getElementById("donors-list");
  document.getElementById("donors-count").textContent = `${state.donors.length} чел.`;

  if (state.donors.length === 0) {
    container.innerHTML = `<div class="empty-state">Список пуст</div>`;
    return;
  }

  container.innerHTML = state.donors
    .map((d) => {
      const cls = d.isEligible ? "eligible" : "quarantine";
      const addrPart = d.address ? ` • ${escapeHtml(d.address)}` : "";
      return `
        <div class="donor-row">
          <div class="donor-row-left">
            <span class="tracker-blood">${escapeHtml(d.bloodGroup)}</span>
            <div>
              <div class="donor-row-name">${escapeHtml(d.fullName)}</div>
              <div class="donor-row-sub">${escapeHtml(d.phone)}${addrPart} • сдал (${escapeHtml(d.bloodGroup)}): ${escapeHtml(d.lastDonationDate)}</div>
            </div>
          </div>
          <span class="donor-status-text ${cls}">${escapeHtml(d.eligibilityStatus)}</span>
        </div>
      `;
    })
    .join("");
}

// --- Modal 1: Volunteer Dispatch ---
async function openDispatchModal(requestId) {
  const req = state.requests.find((r) => r.id === requestId);
  if (!req) return;

  const modal = document.getElementById("volunteer-modal");
  const select = document.getElementById("modal-donor-select");
  const hint = document.getElementById("modal-matches-hint");
  const submitBtn = document.getElementById("modal-submit");
  const summary = document.getElementById("modal-request-summary");

  document.getElementById("modal-request-id").value = String(requestId);
  document.getElementById("modal-note").value = "";

  summary.innerHTML = `<strong>${escapeHtml(req.hospitalName)}</strong> • Группа <strong>${escapeHtml(req.bloodGroup)}</strong><br/>${escapeHtml(req.hospitalAddress)}`;

  select.innerHTML = `<option value="">Загрузка...</option>`;
  submitBtn.disabled = true;
  modal.classList.remove("hidden");

  try {
    const matches = await apiFetch(`/api/requests/${requestId}/matches`);
    if (matches.length === 0) {
      select.innerHTML = `<option value="">Нет доступных совместимых доноров</option>`;
      hint.textContent = "Все подходящие волонтёры уже в пути или на карантине.";
      submitBtn.disabled = true;
    } else {
      const myDonorId = state.session?.donorId;
      select.innerHTML = matches
        .map((m) => {
          const matchLabel = m.matchType === "Exact" ? "Точное совпадение" : "Совместимая";
          const selected = myDonorId && m.id === myDonorId ? "selected" : "";
          return `<option value="${m.id}" ${selected}>${escapeHtml(m.fullName)} (${escapeHtml(m.bloodGroup)} • ${matchLabel})</option>`;
        })
        .join("");
      hint.textContent = `Доступно волонтёров: ${matches.length}`;
      submitBtn.disabled = false;
    }
  } catch (err) {
    showToast(err.message, "error");
    closeDispatchModal();
  }
}

function closeDispatchModal() {
  document.getElementById("volunteer-modal").classList.add("hidden");
}

// --- Modal 2: Doctor Broadcast to Matched Donors ---
async function openBroadcastModal(requestId) {
  const modal = document.getElementById("broadcast-modal");
  const summary = document.getElementById("broadcast-summary");
  const listEl = document.getElementById("broadcast-recipients");

  summary.textContent = "Поиск совместимых доноров в базе...";
  listEl.innerHTML = "";
  modal.classList.remove("hidden");

  try {
    const data = await apiFetch(`/api/requests/${requestId}/broadcast`);
    summary.innerHTML = `
      Заявка: <strong>${escapeHtml(data.hospitalName)}</strong> (нужна группа <strong>${escapeHtml(data.requiredBloodGroup)}</strong>)<br/>
      Найдено и оповещено на сайте: <strong>${data.totalMatchedInDatabase} чел.</strong>
    `;

    if (data.recipients.length === 0) {
      listEl.innerHTML = `<div class="muted-sub">В базе пока нет готовых совместимых доноров вне карантина.</div>`;
    } else {
      listEl.innerHTML = data.recipients
        .map(
          (r) => `
          <div class="broadcast-row">
            <div>
              <div class="donor-row-name">${escapeHtml(r.fullName)} <span class="tracker-blood">${escapeHtml(r.bloodGroup)}</span></div>
              <div class="donor-row-sub">${escapeHtml(r.phone)} • ${escapeHtml(r.address || "г. Кызылорда")}</div>
            </div>
            <a class="btn-wa" href="${escapeHtml(r.whatsAppUrl)}" target="_blank" rel="noopener noreferrer">
              Написать в WhatsApp
            </a>
          </div>
        `
        )
        .join("");
    }
  } catch (err) {
    showToast(err.message, "error");
    closeBroadcastModal();
  }
}

function closeBroadcastModal() {
  document.getElementById("broadcast-modal").classList.add("hidden");
}

// --- Switch Login / Register Tabs ---
function switchAuthMode(mode) {
  document.querySelectorAll(".auth-tab").forEach((t) => {
    t.classList.toggle("active", t.dataset.authMode === mode);
  });

  const loginForm = document.getElementById("login-form");
  const regForm = document.getElementById("register-form");
  document.getElementById("login-error").classList.add("hidden");
  document.getElementById("register-error").classList.add("hidden");

  if (mode === "register") {
    loginForm.classList.add("hidden");
    regForm.classList.remove("hidden");
  } else {
    regForm.classList.add("hidden");
    loginForm.classList.remove("hidden");
  }
}

// --- Events ---
function setupEvents() {
  // Login vs Register Tabs
  document.querySelectorAll(".auth-tab").forEach((tab) => {
    tab.addEventListener("click", () => switchAuthMode(tab.dataset.authMode));
  });

  // Demo Quick Fill
  document.querySelectorAll(".quick-cred-btn").forEach((btn) => {
    btn.addEventListener("click", () => {
      const role = btn.dataset.quickCred;
      switchAuthMode("login");
      document.getElementById("login-phone").value = "+77771234567";
      document.getElementById("login-password").value = role === "hospital" ? "#doctor" : "demo";
      document.getElementById("login-display-name").value =
        role === "hospital" ? "д-р Сабитов (МОБ)" : "";
      document.getElementById("login-error").classList.add("hidden");
    });
  });

  // Login Submit
  document.getElementById("login-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const errorBox = document.getElementById("login-error");
    errorBox.classList.add("hidden");

    const phone = document.getElementById("login-phone").value.trim();
    const password = document.getElementById("login-password").value.trim();
    const displayName = document.getElementById("login-display-name").value.trim();

    try {
      const session = await apiFetch("/api/auth/login", {
        method: "POST",
        body: JSON.stringify({ phone, password, displayName }),
      });
      saveSession(session);
      applySessionUI();
      await refreshAll();
    } catch (err) {
      errorBox.textContent = err.message;
      errorBox.classList.remove("hidden");
    }
  });

  // Registration Submit (ФИО, Адрес, Группа крови, Телефон, Пароль)
  document.getElementById("register-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const errorBox = document.getElementById("register-error");
    errorBox.classList.add("hidden");

    const form = e.currentTarget;
    const payload = {
      fullName: form.fullName.value.trim(),
      address: form.address.value.trim(),
      bloodGroup: form.bloodGroup.value,
      phone: form.phone.value.trim(),
      password: form.password.value.trim(),
    };

    try {
      const session = await apiFetch("/api/auth/register", {
        method: "POST",
        body: JSON.stringify(payload),
      });
      form.reset();
      saveSession(session);
      applySessionUI();
      showToast(`Добро пожаловать, ${session.displayName}! Вы добавлены в базу доноров.`);
      await refreshAll();
    } catch (err) {
      errorBox.textContent = err.message;
      errorBox.classList.remove("hidden");
    }
  });

  // Logout
  document.getElementById("logout-btn").addEventListener("click", async () => {
    try {
      if (state.session?.token) await apiFetch("/api/auth/logout", { method: "POST" });
    } catch {
      // ignore
    }
    saveSession(null);
    document.getElementById("login-password").value = "";
    switchAuthMode("login");
    applySessionUI();
  });

  // Volunteer Alert Banner Action
  document.getElementById("volunteer-alert-banner").addEventListener("click", (e) => {
    const btn = e.target.closest("#banner-respond-btn");
    if (btn) openDispatchModal(Number(btn.dataset.id));
  });

  document.getElementById("map-reset-btn").addEventListener("click", () => {
    if (state.dgMap) state.dgMap.setView(KYZYLORDA_CENTER, KYZYLORDA_ZOOM);
  });

  document.getElementById("urgency-filters").addEventListener("click", (e) => {
    const btn = e.target.closest(".seg-filter");
    if (!btn) return;
    document.querySelectorAll("#urgency-filters .seg-filter").forEach((b) => b.classList.remove("active"));
    btn.classList.add("active");
    state.filter = btn.dataset.filter;
    renderRequests();
  });

  document.getElementById("history-filters").addEventListener("click", (e) => {
    const btn = e.target.closest(".seg-filter");
    if (!btn) return;
    document.querySelectorAll("#history-filters .seg-filter").forEach((b) => b.classList.remove("active"));
    btn.classList.add("active");
    state.historyFilter = btn.dataset.hfilter;
    renderDonationHistory();
  });

  document.getElementById("requests-list").addEventListener("click", async (e) => {
    const mapBtn = e.target.closest('[data-action="focus-map"]');
    if (mapBtn) {
      focusRequestOnMap(Number(mapBtn.dataset.id));
      return;
    }

    const phoneLink = e.target.closest('[data-action="copy-phone"]');
    if (phoneLink && navigator.clipboard) {
      navigator.clipboard.writeText(phoneLink.dataset.phone).catch(() => {});
      showToast(`Номер скопирован: ${phoneLink.dataset.phone}`);
    }

    const dispatchBtn = e.target.closest('[data-action="open-dispatch"]');
    if (dispatchBtn) {
      await openDispatchModal(Number(dispatchBtn.dataset.id));
      return;
    }

    const broadcastBtn = e.target.closest('[data-action="open-broadcast"]');
    if (broadcastBtn) {
      await openBroadcastModal(Number(broadcastBtn.dataset.id));
      return;
    }

    const statusBtn = e.target.closest('[data-action="status"]');
    if (statusBtn) {
      const responseId = Number(statusBtn.dataset.id);
      const newStatus = statusBtn.dataset.status;
      statusBtn.disabled = true;
      try {
        await apiFetch(`/api/responses/${responseId}/status`, {
          method: "PATCH",
          body: JSON.stringify({ status: newStatus }),
        });
        showToast("Статус обновлён");
        await refreshAll();
      } catch (err) {
        showToast(err.message, "error");
        statusBtn.disabled = false;
      }
    }
  });

  // Doctor Announcement Form -> Creates Request + Opens Broadcast Modal!
  document.getElementById("create-request-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const form = e.currentTarget;
    const payload = {
      hospitalName: form.hospitalName.value.trim(),
      hospitalAddress: form.hospitalAddress.value.trim(),
      contactPhone: form.contactPhone.value.trim(),
      bloodGroup: form.bloodGroup.value,
      neededDonors: Number(form.neededDonors.value),
      urgency: form.urgency.value,
      announcement: form.announcement.value.trim(),
    };

    try {
      const created = await apiFetch("/api/requests", {
        method: "POST",
        body: JSON.stringify(payload),
      });
      form.reset();
      form.neededDonors.value = 2;
      showToast("Объявление опубликовано");
      await refreshAll();
      await openBroadcastModal(created.id);
    } catch (err) {
      showToast(err.message, "error");
    }
  });

  // Donor Registration Form (in-page)
  document.getElementById("create-donor-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const form = e.currentTarget;
    const payload = {
      fullName: form.fullName.value.trim(),
      address: form.address.value.trim(),
      bloodGroup: form.bloodGroup.value,
      phone: form.phone.value.trim(),
      lastDonationDate: form.lastDonationDate.value,
      isAvailable: true,
    };

    try {
      const donor = await apiFetch("/api/donors", {
        method: "POST",
        body: JSON.stringify(payload),
      });
      form.reset();
      setDefaultDonorDate();
      showToast(`Донор ${donor.fullName} добавлен в базу`);
      await refreshAll();
    } catch (err) {
      showToast(err.message, "error");
    }
  });

  // Modals Close
  document.getElementById("modal-close").addEventListener("click", closeDispatchModal);
  document.getElementById("modal-cancel").addEventListener("click", closeDispatchModal);
  document.getElementById("volunteer-modal").addEventListener("click", (e) => {
    if (e.target.id === "volunteer-modal") closeDispatchModal();
  });

  document.getElementById("broadcast-close").addEventListener("click", closeBroadcastModal);
  document.getElementById("broadcast-done").addEventListener("click", closeBroadcastModal);
  document.getElementById("broadcast-modal").addEventListener("click", (e) => {
    if (e.target.id === "broadcast-modal") closeBroadcastModal();
  });

  document.addEventListener("keydown", (e) => {
    if (e.key === "Escape") {
      closeDispatchModal();
      closeBroadcastModal();
    }
  });

  document.getElementById("eta-options").addEventListener("click", (e) => {
    const chip = e.target.closest(".eta-chip");
    if (!chip) return;
    document.querySelectorAll(".eta-chip").forEach((c) => c.classList.remove("active"));
    chip.classList.add("active");
    document.getElementById("modal-eta").value = chip.dataset.eta;
  });

  document.getElementById("volunteer-dispatch-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const requestId = Number(document.getElementById("modal-request-id").value);
    const donorId = Number(document.getElementById("modal-donor-select").value);
    const estimatedArrivalMinutes = Number(document.getElementById("modal-eta").value);
    const note = document.getElementById("modal-note").value.trim();

    if (!donorId) return;

    try {
      await apiFetch(`/api/requests/${requestId}/volunteer`, {
        method: "POST",
        body: JSON.stringify({ donorId, estimatedArrivalMinutes, note }),
      });
      closeDispatchModal();
      showToast("Выезд подтверждён");
      await refreshAll();
    } catch (err) {
      showToast(err.message, "error");
    }
  });
}

// --- Init ---
document.addEventListener("DOMContentLoaded", async () => {
  setDefaultDonorDate();
  setupEvents();
  init2GisMap();

  const stored = loadStoredSession();
  if (stored?.token) {
    state.session = stored;
    try {
      const verified = await apiFetch("/api/auth/me");
      saveSession(verified);
    } catch {
      saveSession(null);
    }
  }

  applySessionUI();
  await refreshAll();
});
