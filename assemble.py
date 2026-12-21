"""Assemble the embedded Jellyfin dashboard page before building."""
from pathlib import Path

root = Path(__file__).resolve().parent
page = (root / 'body.html').read_text(encoding='utf-8')
script = (root / 'app.js').read_text(encoding='utf-8')
(root / 'dashboard.html').write_text(page.replace('/* app.js */', script), encoding='utf-8')
