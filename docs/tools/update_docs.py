"""Wrap every documentation page in the shared layout and rebuild the search index.

Each page in docs/ is a full HTML file, but only its <article class="content"> element is
hand-written. This script regenerates everything around it (head, sidebar, breadcrumbs,
previous/next links, footer), adds heading permalinks, rebuilds assets/search-index.js and
checks that every local link, anchor and image resolves.

Usage (from anywhere):  python docs/tools/update_docs.py
Exits with code 1 and lists the problems if a page or link is broken.

To add a page: create the HTML file with an <article class="content"> containing one <h1>,
add it to NAV below, and run the script.
"""

import html
import json
import os
import re
import sys

DOCS_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
REPO_DOCS_URL = "https://github.com/Official-EwE/OceanViz/blob/main/docs/"
VERSION_LABEL = "OceanViz 3 · Unity 6.3 LTS"
SEARCH_INDEX_PATH = "assets/search-index.js"  # Written by this script, so not checked as a link target.

# Sidebar sections, in reading order. Each page is (file name, sidebar title).
NAV = [
    ("About", [
        ("index.html", "Introduction"),
        ("about.html", "License and credits"),
    ]),
    ("Getting started", [
        ("getting-started.html", "Installation and first run"),
        ("concepts.html", "Key concepts"),
    ]),
    ("User manual", [
        ("interface.html", "Interface and controls"),
        ("species-groups.html", "Species groups and views"),
        ("environment.html", "Locations and environment"),
        ("scene-files.html", "Scene files"),
        ("procedural-locations.html", "Procedural locations"),
    ]),
    ("Content creation", [
        ("adding-locations.html", "Adding a location"),
        ("species-presets.html", "Species presets"),
        ("placement-rules.html", "Seabed placement rules"),
        ("creating-assets.html", "Creating 3D assets"),
        ("species-library.html", "Species library"),
    ]),
    ("Scripting", [
        ("scripting-api.html", "SimulationAPI reference"),
        ("scenario-setup.html", "Scripted scenarios"),
        ("video-recording.html", "Recording video"),
    ]),
    ("Engine details", [
        ("architecture.html", "Architecture"),
        ("simulation.html", "Fish simulation"),
        ("rendering.html", "Rendering and streaming"),
        ("terrain-generation.html", "Terrain generation"),
    ]),
    ("Development", [
        ("builds.html", "Building the application"),
        ("editor-tools.html", "Editor tools"),
        ("contributing.html", "Contributing"),
    ]),
]

ARTICLE_RE = re.compile(r'<article class="content"[^>]*>(.*?)</article>', re.S)
H1_RE = re.compile(r"<h1[^>]*>(.*?)</h1>", re.S)
HEADING_RE = re.compile(r'<(h[234])([^>]*)\sid="([^"]+)"([^>]*)>(.*?)</\1>', re.S)
HEADERLINK_RE = re.compile(r'\s*<a class="headerlink"[^>]*>.*?</a>', re.S)
TAG_RE = re.compile(r"<[^>]+>")
ID_RE = re.compile(r'\sid="([^"]+)"')
LINK_RE = re.compile(r'\s(?:href|src)="([^"]+)"')


def plain_text(fragment):
    text = TAG_RE.sub(" ", fragment)
    text = html.unescape(text)
    return re.sub(r"\s+", " ", text).strip()


def read_article(file_name):
    path = os.path.join(DOCS_DIR, file_name)
    if not os.path.exists(path):
        raise SystemExit("Missing page listed in NAV: " + file_name)
    with open(path, encoding="utf-8") as handle:
        source = handle.read()
    match = ARTICLE_RE.search(source)
    if match is None:
        raise SystemExit(file_name + ': no <article class="content"> element')
    return match.group(1).lstrip("\n").rstrip()


def add_headerlinks(article):
    article = HEADERLINK_RE.sub("", article)

    def replace(match):
        tag, before, anchor, after, inner = match.groups()
        link = '<a class="headerlink" href="#' + anchor + '" title="Link to this heading">¶</a>'
        return "<" + tag + before + ' id="' + anchor + '"' + after + ">" + inner.rstrip() + link + "</" + tag + ">"

    return HEADING_RE.sub(replace, article)


def page_sections(article):
    sections = []
    for match in HEADING_RE.finditer(article):
        tag, _, anchor, _, inner = match.groups()
        sections.append((tag, anchor, plain_text(HEADERLINK_RE.sub("", inner)), match.start(), match.end()))
    return sections


def flat_pages():
    pages = []
    for caption, entries in NAV:
        for file_name, title in entries:
            pages.append((caption, file_name, title))
    return pages


def build_sidebar(current_file, current_sections):
    lines = ['<nav class="side-nav" aria-label="Documentation">']
    for caption, entries in NAV:
        lines.append('  <p class="caption">' + html.escape(caption) + "</p>")
        lines.append("  <ul>")
        for file_name, title in entries:
            if file_name == current_file:
                lines.append('    <li class="current"><a href="' + file_name + '" aria-current="page">' + html.escape(title) + "</a>")
                subs = [s for s in current_sections if s[0] == "h2"]
                if subs:
                    lines.append("      <ul>")
                    for _, anchor, text, _, _ in subs:
                        lines.append('        <li><a href="#' + anchor + '">' + html.escape(text) + "</a></li>")
                    lines.append("      </ul>")
                lines.append("    </li>")
            else:
                lines.append('    <li><a href="' + file_name + '">' + html.escape(title) + "</a></li>")
        lines.append("  </ul>")
    lines.append("</nav>")
    return "\n".join("    " + line for line in lines)


def build_page(caption, file_name, title, article, sections, previous_page, next_page):
    h1 = H1_RE.search(article)
    assert h1 is not None, file_name + ": article needs an <h1>"
    page_title = plain_text(HEADERLINK_RE.sub("", h1.group(1)))
    first_paragraph = re.search(r"<p>(.*?)</p>", article, re.S)
    description = ""
    if first_paragraph is not None:
        description = plain_text(first_paragraph.group(1))[:200]

    if file_name == "index.html":
        crumbs = '<a href="index.html">Docs</a>'
        head_title = "OceanViz documentation"
    else:
        crumbs = ('<a href="index.html">Docs</a><span class="sep">»</span>' + html.escape(caption) +
                  '<span class="sep">»</span>' + html.escape(page_title))
        head_title = page_title + " — OceanViz documentation"

    pager = []
    if previous_page is not None:
        pager.append('      <a class="prev" href="' + previous_page[1] + '" rel="prev">← ' + html.escape(previous_page[2]) + "</a>")
    if next_page is not None:
        pager.append('      <a class="next" href="' + next_page[1] + '" rel="next">' + html.escape(next_page[2]) + " →</a>")

    return "\n".join([
        "<!doctype html>",
        '<html lang="en">',
        "<head>",
        '  <meta charset="utf-8">',
        '  <meta name="viewport" content="width=device-width, initial-scale=1">',
        "  <title>" + html.escape(head_title) + "</title>",
        '  <meta name="description" content="' + html.escape(description) + '">',
        '  <link rel="stylesheet" href="assets/style.css">',
        '  <link rel="icon" href="imgs/oceanviz-icon.png">',
        '  <script src="assets/search-index.js" defer></script>',
        '  <script src="assets/docs.js" defer></script>',
        "</head>",
        "<body>",
        "  <!-- Generated by tools/update_docs.py: edit only the <article> below, then run the script. -->",
        '  <aside class="sidebar">',
        '    <div class="side-head">',
        '      <a class="logo" href="index.html"><img src="imgs/oceanviz-logo-light.png" alt="OceanViz"></a>',
        '      <div class="version">' + html.escape(VERSION_LABEL) + "</div>",
        '      <div class="search">',
        '        <input id="search-input" type="search" placeholder="Search docs  ( / )" aria-label="Search the documentation" autocomplete="off">',
        '        <div id="search-results" class="search-results"></div>',
        "      </div>",
        "    </div>",
        build_sidebar(file_name, sections),
        "  </aside>",
        '  <div class="main">',
        '    <div class="topbar">',
        '      <button class="menu-toggle" type="button" aria-label="Show navigation">☰</button>',
        '      <div class="crumbs">' + crumbs + "</div>",
        '      <a class="edit" href="' + REPO_DOCS_URL + file_name + '">Edit on GitHub</a>',
        "    </div>",
        '    <article class="content">',
        article,
        "    </article>",
        '    <nav class="pager" aria-label="Previous and next page">',
        "\n".join(pager),
        "    </nav>",
        '    <footer class="site-footer">',
        "      <hr>",
        "      <p>© Ecopath International Initiative. OceanViz is released under the European Union Public Licence (EUPL) 1.2.</p>",
        '      <p>Found a problem in the docs? <a href="https://github.com/Official-EwE/OceanViz/issues">Report an issue</a>.</p>',
        "    </footer>",
        "  </div>",
        "</body>",
        "</html>",
        "",
    ])


def search_entries(file_name, page_title, article, sections):
    entries = []
    body_start = 0
    if sections:
        body_start = sections[0][3]
    intro = article
    if sections:
        intro = article[:body_start]
    entries.append({"title": page_title, "page": page_title, "url": file_name, "level": 1,
                    "text": plain_text(H1_RE.sub("", intro))[:400]})
    for i, (tag, anchor, text, start, end) in enumerate(sections):
        stop = len(article)
        if i + 1 < len(sections):
            stop = sections[i + 1][3]
        entries.append({"title": text, "page": page_title, "url": file_name + "#" + anchor, "level": 2,
                        "text": plain_text(article[end:stop])[:400]})
    return entries


def check_links(pages_html):
    problems = []
    ids = {}
    for file_name, text in pages_html.items():
        ids[file_name] = set(ID_RE.findall(text))
    for file_name, text in pages_html.items():
        for target in LINK_RE.findall(text):
            if target.startswith(("http://", "https://", "mailto:")):
                continue
            path, _, anchor = target.partition("#")
            if path == "":
                path = file_name
            if path == SEARCH_INDEX_PATH:
                continue
            if not os.path.exists(os.path.join(DOCS_DIR, path)):
                problems.append(file_name + ": missing file " + target)
                continue
            if anchor and path.endswith(".html"):
                if path not in ids:
                    problems.append(file_name + ": link to page outside NAV " + target)
                elif anchor not in ids[path]:
                    problems.append(file_name + ": missing anchor " + target)
    return problems


def main():
    pages = flat_pages()
    file_names = [p[1] for p in pages]
    assert len(file_names) == len(set(file_names)), "A page is listed twice in NAV"

    outputs = {}
    index = []
    for i, (caption, file_name, title) in enumerate(pages):
        article = add_headerlinks(read_article(file_name))
        sections = page_sections(article)
        previous_page = None
        next_page = None
        if i > 0:
            previous_page = pages[i - 1]
        if i + 1 < len(pages):
            next_page = pages[i + 1]
        outputs[file_name] = build_page(caption, file_name, title, article, sections, previous_page, next_page)
        h1 = H1_RE.search(article)
        index.extend(search_entries(file_name, plain_text(HEADERLINK_RE.sub("", h1.group(1))), article, sections))

    orphans = [f for f in os.listdir(DOCS_DIR) if f.endswith(".html") and f not in outputs]
    problems = check_links(outputs)
    for orphan in orphans:
        problems.append(orphan + ": page is not listed in NAV")
    if problems:
        print("Documentation problems:")
        for problem in problems:
            print("  " + problem)
        sys.exit(1)

    for file_name, text in outputs.items():
        with open(os.path.join(DOCS_DIR, file_name), "w", encoding="utf-8", newline="\n") as handle:
            handle.write(text)
    with open(os.path.join(DOCS_DIR, SEARCH_INDEX_PATH), "w", encoding="utf-8", newline="\n") as handle:
        handle.write("// Generated by tools/update_docs.py. Do not edit.\n")
        handle.write("window.OCEANVIZ_SEARCH_INDEX = " + json.dumps(index, ensure_ascii=False, indent=0) + ";\n")
    print("Updated " + str(len(outputs)) + " pages and " + str(len(index)) + " search entries.")


if __name__ == "__main__":
    main()
