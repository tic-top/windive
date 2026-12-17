const chinese = document.documentElement.lang === "zh-CN"
const copyButton = document.querySelector("#copy")
const copyLabel = copyButton ? copyButton.textContent : ""

/* ---------- Theme Toggle ---------- */
const themeToggle = document.querySelector("#theme-toggle")
const themeIcon = document.querySelector("#theme-icon use")
const prefersDark = window.matchMedia("(prefers-color-scheme: dark)")

function currentTheme() {
  const saved = localStorage.getItem("windive-theme")
  if (saved === "light" || saved === "dark") return saved
  return prefersDark.matches ? "dark" : "light"
}

function applyTheme(theme, persist = false) {
  document.documentElement.dataset.theme = theme
  if (themeIcon) themeIcon.setAttribute("href", theme === "dark" ? "#sun" : "#moon")
  if (persist) {
    try { localStorage.setItem("windive-theme", theme) } catch {}
  }
}

applyTheme(currentTheme())
prefersDark.addEventListener("change", () => {
  if (!localStorage.getItem("windive-theme")) applyTheme(prefersDark.matches ? "dark" : "light")
})
if (themeToggle) {
  themeToggle.addEventListener("click", () => {
    const next = document.documentElement.dataset.theme === "dark" ? "light" : "dark"
    applyTheme(next, true)
  })
}

/* ---------- Tab Groups ---------- */
function activateOption(group, button) {
  const buttons = group.querySelectorAll("button")
  for (const item of buttons) {
    const active = item === button
    item.setAttribute("aria-pressed", String(active))
    const panel = document.getElementById(item.getAttribute("aria-controls"))
    if (panel) panel.hidden = !active
  }
  const caption = button.dataset.caption
  if (caption) {
    const el = document.querySelector("#preview-caption")
    if (el) el.textContent = caption
  }
  const hint = button.dataset.hint
  if (hint) {
    const el = document.querySelector("#hint")
    if (el) el.textContent = hint
    if (copyButton) copyButton.textContent = copyLabel
  }
}

for (const group of document.querySelectorAll(".options")) {
  for (const button of group.querySelectorAll("button")) {
    button.addEventListener("click", () => activateOption(group, button))
  }
}

/* ---------- OS Detection ---------- */
const ua = `${navigator.userAgentData?.platform || ""} ${navigator.platform || ""} ${navigator.userAgent || ""}`
const detectedOS = /Win/i.test(ua) ? "windows" : /Mac/i.test(ua) ? "macos" : null

if (detectedOS) {
  const card = document.querySelector(`.dl-card[data-os="${detectedOS}"]`)
  if (card) card.classList.add("recommended")

  const heroLabel = document.querySelector("#hero-download-label")
  if (heroLabel) {
    if (detectedOS === "windows") {
      heroLabel.textContent = chinese ? "下载 Windows 版" : "Download for Windows"
    } else {
      heroLabel.textContent = chinese ? "下载 macOS 版" : "Download for macOS"
    }
  }

  const termBtn = document.querySelector(`.terminal-tabs button[data-term-os="${detectedOS}"]`)
  if (termBtn) activateOption(termBtn.closest(".options"), termBtn)
}

/* ---------- Copy Snippet ---------- */
if (copyButton) {
  copyButton.addEventListener("click", async () => {
    const snippet = document.querySelector(".terminal pre:not([hidden])")
    if (!snippet) return
    try {
      await navigator.clipboard.writeText(snippet.textContent)
      copyButton.textContent = chinese ? "已复制" : "Copied"
    } catch {
      const range = document.createRange()
      range.selectNodeContents(snippet)
      const selection = window.getSelection()
      selection.removeAllRanges()
      selection.addRange(range)
      copyButton.textContent = chinese ? "已选中，请复制" : "Selected, press copy"
    }
  })
}

/* ---------- Progressive Latest Release Metadata ---------- */
function formatMB(bytes) {
  if (!bytes || bytes <= 0) return ""
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`
}

async function hydrateLatestRelease() {
  try {
    const res = await fetch("https://api.github.com/repos/tic-top/windive/releases/latest", {
      headers: { Accept: "application/vnd.github+json" },
    })
    if (!res.ok) return
    const rel = await res.json()
    if (!rel?.tag_name) return

    const verEl = document.querySelector("#release-version")
    const pillEl = document.querySelector("#release-pill")
    if (verEl) verEl.textContent = rel.tag_name
    if (pillEl && rel.html_url) pillEl.href = rel.html_url

    const assets = Array.isArray(rel.assets) ? rel.assets : []
    const macAsset = assets.find((a) => /\.dmg$/i.test(a.name))
    const winAsset = assets.find((a) => /\.exe$/i.test(a.name))

    if (macAsset) {
      const link = document.querySelector("#dl-mac")
      const note = document.querySelector("#dl-mac-note")
      if (link) link.href = macAsset.browser_download_url
      if (note) note.textContent = `${rel.tag_name} · DMG · ${formatMB(macAsset.size)}`
    }
    if (winAsset) {
      const link = document.querySelector("#dl-win")
      const note = document.querySelector("#dl-win-note")
      if (link) link.href = winAsset.browser_download_url
      if (note) note.textContent = `${rel.tag_name} · EXE · ${formatMB(winAsset.size)}`
    }

    const heroDl = document.querySelector("#hero-download")
    if (heroDl && detectedOS === "macos" && macAsset) heroDl.href = macAsset.browser_download_url
    if (heroDl && detectedOS === "windows" && winAsset) heroDl.href = winAsset.browser_download_url
  } catch {
    // Keep static fallback links when offline or rate-limited.
  }
}

hydrateLatestRelease()
