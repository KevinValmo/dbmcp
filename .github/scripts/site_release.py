"""Writes the latest GitHub release of dbmcp into the site, before it is published.

    python3 .github/scripts/site_release.py site

The pages hold placeholders such as @@VERSION@@ and @@WIN_SHA256@@; this script replaces them in every .html
and .txt file of the folder with the version, the date, the download links, the sizes and the SHA-256 of the
latest release. Without a release yet, the version comes from DbMcp.csproj and the links lead to the releases
page. A placeholder left over fails the script, so the site is never published with one.

GITHUB_REPOSITORY names the repository (KevinValmo/dbmcp by default); GH_TOKEN or GITHUB_TOKEN, if set,
authenticates the requests to the GitHub API.
"""

import json
import os
import pathlib
import re
import sys
import urllib.error
import urllib.request
import xml.etree.ElementTree as ElementTree
from datetime import datetime

REPOSITORY = os.environ.get("GITHUB_REPOSITORY", "KevinValmo/dbmcp")
PROJECT = pathlib.Path(__file__).resolve().parents[2] / "src" / "DbMcp" / "DbMcp.csproj"

# The packages release.yml uploads, by the key of their placeholders.
PACKAGES = {"WIN": "win-x64.zip", "LINUX": "linux-x64.tar.gz", "MAC": "osx-arm64.tar.gz"}


def request(url, accept="application/vnd.github+json"):
    headers = {"Accept": accept, "User-Agent": "dbmcp-site", "X-GitHub-Api-Version": "2022-11-28"}
    token = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN")
    if token:
        headers["Authorization"] = f"Bearer {token}"
    with urllib.request.urlopen(urllib.request.Request(url, headers=headers), timeout=30) as response:
        return response.read()


def latest_release():
    try:
        return json.loads(request(f"https://api.github.com/repos/{REPOSITORY}/releases/latest"))
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return None
        raise


def size(length):
    return f"{length / (1024 * 1024):.1f} MB"


def checksums(release):
    """The SHA-256 of each package, from the SHA256SUMS of the release."""
    asset = next((a for a in release["assets"] if a["name"] == "SHA256SUMS"), None)
    if asset is None:
        sys.exit(f"The release {release['tag_name']} has no SHA256SUMS.")
    text = request(asset["url"], accept="application/octet-stream").decode()
    return {name.lstrip("*"): digest for digest, name in (line.split() for line in text.splitlines() if line.strip())}


def from_release(release):
    version = release["tag_name"].removeprefix("v")
    published = datetime.fromisoformat(release["published_at"].replace("Z", "+00:00"))
    sums = checksums(release)
    values = {
        "VERSION": version,
        "RELEASED": f"Released {published.day} {published:%B %Y}",
        "RELEASE_URL": release["html_url"],
    }
    for key, suffix in PACKAGES.items():
        asset = next((a for a in release["assets"] if a["name"].endswith(suffix)), None)
        if asset is None:
            sys.exit(f"The release {release['tag_name']} has no package *{suffix}.")
        values[f"{key}_FILE"] = asset["name"]
        values[f"{key}_URL"] = asset["browser_download_url"]
        values[f"{key}_SIZE"] = size(asset["size"])
        values[f"{key}_SHA256"] = sums.get(asset["name"]) or sys.exit(f"SHA256SUMS does not list {asset['name']}.")
    return values


def without_release():
    """Before the first release: the version being prepared, and links to the releases page."""
    version = ElementTree.parse(PROJECT).getroot().findtext("./PropertyGroup/Version")
    releases = f"https://github.com/{REPOSITORY}/releases"
    values = {
        "VERSION": version,
        "RELEASED": "Not released yet",
        "RELEASE_URL": releases,
    }
    for key, suffix in PACKAGES.items():
        values[f"{key}_FILE"] = f"dbmcp-{version}-{suffix}"
        values[f"{key}_URL"] = releases
        values[f"{key}_SIZE"] = "size with the release"
        values[f"{key}_SHA256"] = "published with the release"
    return values


def main():
    site = pathlib.Path(sys.argv[1] if len(sys.argv) > 1 else "site")
    release = latest_release()
    values = from_release(release) if release else without_release()
    print(f"Site: dbmcp {values['VERSION']}, {values['RELEASED'].lower()}")

    leftovers = []
    for page in sorted(p for p in site.rglob("*") if p.suffix in (".html", ".txt")):
        text = page.read_text(encoding="utf-8")
        filled = re.sub(r"@@([A-Z0-9_]+)@@", lambda m: values.get(m.group(1), m.group(0)), text)
        if filled != text:
            page.write_text(filled, encoding="utf-8", newline="\n")
        leftovers += [f"{page}: {m}" for m in sorted(set(re.findall(r"@@[A-Z0-9_]+@@", filled)))]
    if leftovers:
        sys.exit("Placeholders with no value:\n" + "\n".join(leftovers))


if __name__ == "__main__":
    main()
