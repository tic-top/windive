const replay = document.querySelector(".replay")
const screenView = replay.querySelector(".screen")
const sample = document.querySelector("#sample")
const playButton = document.querySelector("#replay")
const timers = []

function resetReplay() {
  timers.splice(0).forEach(clearTimeout)
  screenView.dataset.step = "green"
  playButton.disabled = false
  playButton.lastChild.textContent = "回放"
}

function playRound() {
  resetReplay()
  const interval = Number(sample.value)
  replay.style.setProperty("--interval", `${interval}ms`)
  playButton.disabled = true
  playButton.lastChild.textContent = "回放中"
  screenView.dataset.step = "first"
  timers.push(setTimeout(() => {
    screenView.dataset.step = "second"
    timers.push(setTimeout(() => {
      screenView.dataset.step = "done"
      playButton.disabled = false
      playButton.lastChild.textContent = "再看一次"
    }, interval))
  }, 520))
}

playButton.addEventListener("click", playRound)
sample.addEventListener("change", playRound)
document.querySelector("#preview").addEventListener("click", () => {
  resetReplay()
  timers.push(setTimeout(playRound, 650))
})
