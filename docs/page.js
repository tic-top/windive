const copyButton = document.querySelector("#copy")
const copyLabel = copyButton.textContent
const chinese = document.documentElement.lang === "zh-CN"

for (const group of document.querySelectorAll(".options")) {
  const buttons = group.querySelectorAll("button")
  for (const button of buttons) {
    button.addEventListener("click", () => {
      for (const item of buttons) {
        item.setAttribute("aria-pressed", String(item === button))
        document.getElementById(item.getAttribute("aria-controls")).hidden = item !== button
      }
      const hint = button.dataset.hint
      if (hint) {
        document.querySelector("#hint").textContent = hint
        copyButton.textContent = copyLabel
      }
    })
  }
}

copyButton.addEventListener("click", async () => {
  const snippet = document.querySelector(".terminal pre:not([hidden])")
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
