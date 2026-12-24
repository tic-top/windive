import json
import os
import subprocess
import time
import uuid
from pathlib import Path


def commit():
    try:
        found = subprocess.run(["git", "rev-parse", "HEAD"], cwd=Path(__file__).parent, capture_output=True, text=True, timeout=5)
    except (OSError, subprocess.TimeoutExpired):
        return None
    return found.stdout.strip() or None


GATEWAY_COMMIT = commit()


def save(report, image):
    root = Path(os.getenv("SD_STUCK_DIR") or Path.home() / ".cache/openskydive/stuck")
    root.mkdir(parents=True, exist_ok=True)
    folder = root / f"{time.strftime('%Y%m%d-%H%M%S')}-{uuid.uuid4().hex[:8]}"
    folder.mkdir(mode=0o700)
    image.save(folder / "screen.png")
    text = json.dumps(report | {"gateway_commit": GATEWAY_COMMIT}, ensure_ascii=False, indent=1)
    (folder / "report.json").write_text(text + "\n")
    return folder
