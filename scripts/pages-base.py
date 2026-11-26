import os
from pathlib import Path

index = Path(os.environ["PUBLISH_ROOT"]) / "index.html"
base = os.environ["PAGES_BASE"].rstrip("/") + "/"
html = index.read_text(encoding="utf-8")
marker = '<base href="/" />'
if html.count(marker) != 1:
    raise SystemExit("Se esperaba una única etiqueta base en index.html.")
index.write_text(html.replace(marker, f'<base href="{base}" />'), encoding="utf-8")
