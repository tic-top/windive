const copyButton = document.querySelector("#copy")
const hints = {
  "build-mac": "macOS · Terminal",
  "build-windows": "Windows · VS 2022 x64 Native Tools command prompt"
}

for (const group of document.querySelectorAll(".options")) {
  const buttons = group.querySelectorAll("button")
  for (const button of buttons) {
    button.addEventListener("click", () => {
      for (const item of buttons) {
        item.setAttribute("aria-pressed", String(item === button))
        document.getElementById(item.getAttribute("aria-controls")).hidden = item !== button
      }
      const hint = hints[button.getAttribute("aria-controls")]
      if (hint) {
        document.querySelector("#hint").textContent = hint
        copyButton.textContent = "Copy"
      }
    })
  }
}

copyButton.addEventListener("click", async () => {
  const snippet = document.querySelector(".terminal pre:not([hidden])")
  try {
    await navigator.clipboard.writeText(snippet.textContent)
    copyButton.textContent = "Copied"
  } catch {
    const range = document.createRange()
    range.selectNodeContents(snippet)
    const selection = window.getSelection()
    selection.removeAllRanges()
    selection.addRange(range)
    copyButton.textContent = "Selected, press copy"
  }
})
