#!/usr/bin/env python3
"""Builds a Kentico Xperience 13 sample database script from the Kentico 11 kayak sample.
Usage: make_sample13.py <kentico11-sample.sql> <kentico13-sample.sql>"""
import hashlib, json, re, sys

src = open(sys.argv[1], encoding='utf-8').read()

# ---------- SQL value tokenizer ----------
def parse_values(text):
    """Parses '(..),(..)' rows after VALUES into lists of Python values. Skips -- comments."""
    rows, i, n = [], 0, len(text)
    row, cur = None, None
    while i < n:
        c = text[i]
        if row is None:
            if text.startswith('--', i):
                i = text.index('\n', i) + 1; continue
            if c == '(':
                row = []; i += 1; continue
            i += 1; continue
        # inside a row
        if c.isspace() or c == ',':
            i += 1; continue
        if c == ')':
            rows.append(row); row = None; i += 1; continue
        if c in "N'" and (c == "'" or text[i+1] == "'"):
            if c == 'N': i += 1
            i += 1; buf = []
            while True:
                j = text.index("'", i)
                buf.append(text[i:j])
                if j + 1 < n and text[j+1] == "'":
                    buf.append("'"); i = j + 2
                else:
                    i = j + 1; break
            row.append(''.join(buf)); continue
        m = re.match(r'NULL|0x[0-9A-Fa-f]+|-?\d+(?:\.\d+)?', text[i:])
        if not m: raise ValueError('bad token near: ' + text[i:i+60])
        tok = m.group(0)
        row.append(None if tok == 'NULL' else ('HEX:' + tok if tok.startswith('0x') else tok))
        i += len(tok)
    return rows

def sql(v):
    if v is None: return 'NULL'
    if isinstance(v, bool): return '1' if v else '0'
    if isinstance(v, int): return str(v)
    if isinstance(v, str) and v.startswith('HEX:'): return v[4:]
    if isinstance(v, str) and re.fullmatch(r'-?\d+(\.\d+)?', v): return v
    return "N'" + str(v).replace("'", "''") + "'"

ins_re = re.compile(r'INSERT INTO CMS_Document \(([^)]*)\)\s*VALUES\s*(.*?);\n', re.S)
docs = {}
for m in ins_re.finditer(src):
    cols = [c.strip() for c in m.group(1).split(',')]
    for r in parse_values(m.group(2)):
        d = dict(zip(cols, r)); docs[int(d['DocumentID'])] = d

tree_re = re.compile(r'INSERT INTO CMS_Tree \(([^)]*)\)\s*VALUES\s*(.*?);\n', re.S)
nodes = {}
for m in tree_re.finditer(src):
    cols = [c.strip() for c in m.group(1).split(',')]
    for r in parse_values(m.group(2)):
        d = dict(zip(cols, r)); nodes[int(d['NodeID'])] = d

# Story content update (Part 4) replaces document 4's regions.
story = re.search(r"UPDATE CMS_Document SET DocumentContent =\s*(N'.*?')\s*WHERE DocumentID = 4;", src, re.S).group(1)
docs[4]['DocumentContent'] = parse_values('(' + story + ')')[0][0]

def regions(content):
    if not content: return []
    return [(m.group(1), m.group(2)) for m in re.finditer(r'<webpart id="([^;"]+);[^"]*"><!\[CDATA\[(.*?)\]\]></webpart>', content, re.S)]

# ---------- Page Builder JSON ----------
gid = iter(range(1, 10000))
def g(): return 'b0a1d000-0000-4000-8000-%012d' % next(gid)
def text_widget(html, extra_variants=()):
    variants = [{"identifier": g(), "name": None, "properties": {"text": html}}]
    for name, cond, h in extra_variants:
        variants.append({"identifier": g(), "name": name, "properties": {"text": h},
                         "conditionTypeParameters": cond})
    w = {"identifier": g(), "type": "KayakShop.Widget.Text", "variants": variants}
    if extra_variants: w["conditionType"] = "KayakShop.Personalization.IsReturningVisitor"
    return w
def area(identifier, widgets):
    return {"identifier": identifier, "sections": [{"identifier": g(), "type": "KayakShop.Section.SingleColumn",
            "properties": {"theme": "light"}, "zones": [{"identifier": g(), "name": "main", "widgets": widgets}]}]}

TEMPLATES = {'1': 'KayakShop.TextPage', '2': 'KayakShop.StoryPage', '3': 'KayakShop.ListingPage'}
def template_json(tid, docid):
    if tid is None: return None
    props = {"showSidebar": tid == '2'}
    return json.dumps({"identifier": TEMPLATES[tid], "configurationIdentifier": '7e3a1000-0000-4000-8000-%012d' % docid,
                       "properties": props}, separators=(',', ':'))

def widgets_json(docid, content):
    regs = dict(regions(content))
    if not regs: return None
    if docid == 4:   # Story: areas in template order; extra non-text widget
        cta = {"identifier": g(), "type": "KayakShop.Widget.CallToAction",
               "variants": [{"identifier": g(), "name": None, "properties": {"label": "Visit the shop",
               "pages": [{"nodeGuid": "0de50000-0000-4000-8000-000000000005"}]}}]}
        areas = [area("intro", [text_widget(regs['storyintro'])]),
                 area("story", [text_widget(regs['storybody']), cta])]
    elif docid == 2:  # Home: a personalised text widget (two variants); the first one is the default
        areas = [area("main", [text_widget(regs['text'], [("Returning visitors", {"days": 30},
                 "<h1>Welcome back</h1><p>See what is new this season.</p>")])])]
    else:
        areas = [area("main", [text_widget(h) for _, h in regions(content)])]
    return json.dumps({"editableAreas": areas}, separators=(',', ':'), ensure_ascii=False)

# ---------- documents ----------
NEWCOLS = ['DocumentID', 'DocumentName', 'DocumentModifiedWhen', 'DocumentForeignKeyValue', 'DocumentCreatedWhen',
           'DocumentPublishFrom', 'DocumentPublishTo', 'DocumentCulture', 'DocumentNodeID', 'DocumentPageTitle',
           'DocumentPageKeyWords', 'DocumentPageDescription', 'DocumentContent', 'DocumentIsArchived', 'DocumentGUID',
           'DocumentCanBePublished', 'DocumentShowInMenu', 'DocumentPageTemplateConfiguration', 'DocumentPageBuilderWidgets']
def doc_row(d):
    did = int(d['DocumentID'])
    out = {k: d.get(k) for k in NEWCOLS}
    out['DocumentContent'] = None
    out['DocumentShowInMenu'] = '0' if d.get('DocumentMenuItemHideInNavigation') == '1' else '1'
    out['DocumentPageTemplateConfiguration'] = template_json(d.get('DocumentPageTemplateID'), did)
    out['DocumentPageBuilderWidgets'] = widgets_json(did, d.get('DocumentContent'))
    return '(' + ', '.join(sql(out[k]) for k in NEWCOLS) + ')'

def doc_insert(ids, comment=None):
    lines = []
    if comment: lines.append(comment)
    lines.append('SET IDENTITY_INSERT CMS_Document ON;')
    lines.append('INSERT INTO CMS_Document (' + ', '.join(NEWCOLS) + ') VALUES')
    lines.append(',\n'.join(doc_row(docs[i]) for i in ids) + ';')
    lines.append('SET IDENTITY_INSERT CMS_Document OFF;')
    return '\n'.join(lines) + '\n'

out = src

# Header and database name
out = re.sub(r'\A(?:--[^\n]*\n)+', '''-- Kentico Xperience 13 sample database for the migrator: the same invented kayak shop as kentico11-sample.sql,
-- reshaped the way Kentico Xperience 13 (MVC) stores it. Table and column names and types follow the KX13 table
-- models in Kentico's MIT-licensed migration tool (Migration.Tool.KX13), limited to what a reader needs.
-- What differs from the Kentico 11 sample:
--   * CMSDBVersion 13.0; the home page is the setting CMSHomePagePath (CMSDefaultAliasPath is gone).
--   * CMS_Document has no DocumentUrlPath, DocumentExtensions, DocumentPageTemplateID, DocumentShowInSiteMap or
--     DocumentMenuItemHideInNavigation; it has DocumentShowInMenu, DocumentPageTemplateConfiguration (JSON) and
--     DocumentPageBuilderWidgets (JSON). Editable text lives in Page Builder widgets, not in DocumentContent.
--   * No CMS_PageTemplate rows and no CMS_DocumentAlias: URLs are in CMS_PageUrlPath, old URLs in
--     CMS_PageFormerUrlPath, extra URLs in CMS_AlternativeUrl. There are no wildcard aliases in KX13.
--   * CMS_Class has the KX13 page type flags (ClassHasURL, ClassUsesPageBuilder, ...).
-- Widget, section and template identifiers (KayakShop.*) are invented: every real KX13 site defines its own.
-- Generated by make_sample13.py from kentico11-sample.sql. All content is invented.
-- Run with sqlcmd (scripts/restore-sample13.sh); batches are separated by GO.
-- Never point this script at a real database: it drops and recreates Kentico13Sample.
''', out, count=1)
out = out.replace('Kentico11Sample', 'Kentico13Sample')
out = out.replace('USE Kentico13Sample;\nGO\n', 'USE Kentico13Sample;\nGO\nSET QUOTED_IDENTIFIER ON;\nGO\n', 1)

# Settings
out = out.replace("N'CMSDBVersion', N'Database version', N'11.0'", "N'CMSDBVersion', N'Database version', N'13.0'")
out = out.replace("(N'CMSDefaultAliasPath', N'Default alias path', N'/Home'", "(N'CMSHomePagePath', N'Home page', N'/Home'")
out = out.replace('-- CMSDBVersion is global (SiteID null); the other two are per site.',
                  '-- CMSDBVersion is global (SiteID null); the other two are per site. KX13 keeps the home page in CMSHomePagePath.')

# CMS_Site: presentation URL of the MVC site
out = out.replace("    SiteLastModified datetime2(7) NOT NULL\n);",
                  "    SiteLastModified datetime2(7) NOT NULL,\n    SitePresentationURL nvarchar(400) NULL\n);", 1)
out = out.replace("'8b5d1a40-3c2e-4f6a-9d71-0a1b2c3d4e01', '2018-03-01T09:00:00');",
                  "'8b5d1a40-3c2e-4f6a-9d71-0a1b2c3d4e01', '2018-03-01T09:00:00');\nUPDATE CMS_Site SET SitePresentationURL = N'https://www.kayaks.example' WHERE SiteID = 1;", 1)

# CMS_Class: KX13 page type flags (defaults; set per class at the end of Part 3)
out = out.replace("    ClassGUID uniqueidentifier NOT NULL\n);",
"""    ClassGUID uniqueidentifier NOT NULL,
    ClassUsesPageBuilder bit NOT NULL DEFAULT (0),
    ClassIsNavigationItem bit NOT NULL DEFAULT (0),
    ClassHasURL bit NOT NULL DEFAULT (1),
    ClassHasMetadata bit NOT NULL DEFAULT (1),
    ClassURLPattern nvarchar(200) NULL
);""", 1)

# Drop CMS_PageTemplate table and rows
out = re.sub(r'CREATE TABLE CMS_PageTemplate \(.*?\);\n\n', '', out, count=1, flags=re.S)
out = re.sub(r'-- Page templates with editable text web parts\..*?SET IDENTITY_INSERT CMS_PageTemplate OFF;\nGO\n',
             '-- KX13 MVC page templates are code (KayakShop.TextPage, KayakShop.StoryPage, KayakShop.ListingPage);\n'
             '-- a page stores the template it uses in DocumentPageTemplateConfiguration.\n', out, count=1, flags=re.S)

# CMS_Document table
out = re.sub(r'CREATE TABLE CMS_Document \(.*?\);\n', '''CREATE TABLE CMS_Document (
    DocumentID int IDENTITY(1,1) NOT NULL PRIMARY KEY,
    DocumentName nvarchar(100) NOT NULL,
    DocumentModifiedWhen datetime2(7) NULL,
    DocumentForeignKeyValue int NULL,
    DocumentCreatedWhen datetime2(7) NULL,
    DocumentPublishFrom datetime2(7) NULL,
    DocumentPublishTo datetime2(7) NULL,
    DocumentCulture nvarchar(50) NOT NULL,
    DocumentNodeID int NOT NULL,
    DocumentPageTitle nvarchar(max) NULL,
    DocumentPageKeyWords nvarchar(max) NULL,
    DocumentPageDescription nvarchar(max) NULL,
    DocumentContent nvarchar(max) NULL,
    DocumentIsArchived bit NULL,
    DocumentGUID uniqueidentifier NULL,
    DocumentCanBePublished bit NOT NULL DEFAULT (1),
    DocumentPageBuilderWidgets nvarchar(max) NULL,
    DocumentPageTemplateConfiguration nvarchar(max) NULL,
    DocumentABTestConfiguration nvarchar(max) NULL,
    DocumentShowInMenu bit NOT NULL
);
''', out, count=1, flags=re.S)

# CMS_DocumentAlias -> URL tables
out = re.sub(r'CREATE TABLE CMS_DocumentAlias \(.*?\);\n', '''CREATE TABLE CMS_PageUrlPath (
    PageUrlPathID int IDENTITY(1,1) NOT NULL PRIMARY KEY,
    PageUrlPathGUID uniqueidentifier NOT NULL,
    PageUrlPathCulture nvarchar(50) NOT NULL,
    PageUrlPathNodeID int NOT NULL,
    PageUrlPathUrlPath nvarchar(2000) NOT NULL,
    PageUrlPathUrlPathHash nvarchar(64) NOT NULL,
    PageUrlPathSiteID int NOT NULL,
    PageUrlPathLastModified datetime2(7) NOT NULL
);

CREATE TABLE CMS_PageFormerUrlPath (
    PageFormerUrlPathID int IDENTITY(1,1) NOT NULL PRIMARY KEY,
    PageFormerUrlPathUrlPath nvarchar(2000) NOT NULL,
    PageFormerUrlPathUrlPathHash nvarchar(64) NOT NULL,
    PageFormerUrlPathCulture nvarchar(50) NOT NULL,
    PageFormerUrlPathNodeID int NOT NULL,
    PageFormerUrlPathSiteID int NOT NULL,
    PageFormerUrlPathLastModified datetime2(7) NOT NULL
);

CREATE TABLE CMS_AlternativeUrl (
    AlternativeUrlID int IDENTITY(1,1) NOT NULL PRIMARY KEY,
    AlternativeUrlGUID uniqueidentifier NOT NULL,
    AlternativeUrlDocumentID int NOT NULL,
    AlternativeUrlSiteID int NOT NULL,
    AlternativeUrlUrl nvarchar(400) NOT NULL,
    AlternativeUrlLastModified datetime2(7) NOT NULL
);
''', out, count=1, flags=re.S)

# Root document insert (Part 1)
out = re.sub(r'SET IDENTITY_INSERT CMS_Document ON;\nINSERT INTO CMS_Document \(DocumentID, DocumentName, DocumentModifiedWhen, DocumentForeignKeyValue, DocumentCreatedWhen, DocumentCulture, DocumentNodeID,\n    DocumentShowInSiteMap.*?SET IDENTITY_INSERT CMS_Document OFF;\n',
             lambda m: doc_insert([1]), out, count=1, flags=re.S)
# Main documents (Part 2)
out = re.sub(r'SET IDENTITY_INSERT CMS_Document ON;\nINSERT INTO CMS_Document \(DocumentID, DocumentName, DocumentModifiedWhen, DocumentForeignKeyValue, DocumentCreatedWhen, DocumentPublishFrom, DocumentPublishTo, DocumentUrlPath.*?SET IDENTITY_INSERT CMS_Document OFF;\n',
             lambda m: doc_insert(list(range(2, 26)), '-- Draft (23): not allowed to be published. Archived (24): also not publishable. Scheduled (25): publish window opens in 2099.\n'
                                  '-- Page Builder: /Home has a personalised widget (two variants, the first is the default); /Story has two\n'
                                  '-- editable areas (intro, story) and a call-to-action widget that holds no text.'), out, count=1, flags=re.S)
# File documents (Part 3)
out = re.sub(r'SET IDENTITY_INSERT CMS_Document ON;\nINSERT INTO CMS_Document \([^)]*\) VALUES\n\(26,.*?SET IDENTITY_INSERT CMS_Document OFF;\n',
             lambda m: doc_insert([26, 27, 28]), out, count=1, flags=re.S)
# Linked node document (Part 6)
out = re.sub(r'SET IDENTITY_INSERT CMS_Document ON;\nINSERT INTO CMS_Document \([^)]*\)\nVALUES \(29,.*?SET IDENTITY_INSERT CMS_Document OFF;\n',
             lambda m: doc_insert([29]), out, count=1, flags=re.S)

# Part 4: the Story content now lives in its widgets
out = re.sub(r"-- Story \(two regions\).*?WHERE DocumentID = 4;\n",
             "-- The Story links (page links in several forms, a short URL, a brand route with a space, an attachment image,\n"
             "-- a media library link, an external link, mailto and an anchor) are in its Page Builder widgets (Part 2).\n",
             out, count=1, flags=re.S)

# Class flags, after all classes exist (end of Part 3, before the media GO)
out = out.replace("UPDATE CONTENT_Article SET ArticleTeaserImage = 'a77ac000-0000-4000-8000-000000000006' WHERE ArticleID = 1;\nGO\n",
"""UPDATE CONTENT_Article SET ArticleTeaserImage = 'a77ac000-0000-4000-8000-000000000006' WHERE ArticleID = 1;

-- KX13 page type flags. Root and folders have no URL and no metadata; menu items use Page Builder.
UPDATE CMS_Class SET ClassHasURL = 0, ClassHasMetadata = 0 WHERE ClassName IN (N'CMS.Root', N'CMS.Folder');
UPDATE CMS_Class SET ClassUsesPageBuilder = 1, ClassIsNavigationItem = 1 WHERE ClassName = N'CMS.MenuItem';
UPDATE CMS_Class SET ClassURLPattern = N'/Catalog/Brands/{% NodeAlias %}' WHERE ClassName = N'DEMO.Brand';
GO
""", 1)

# Part 5: URL paths
classes_without_url = {'1', '2'}   # CMS.Root, CMS.Folder
def h(p): return hashlib.sha256(p.lower().encode()).hexdigest()
url_rows, n = [], 0
for nid in sorted(nodes):
    nd = nodes[nid]
    if nd['NodeClassID'] in classes_without_url or nid == 29: continue
    path = nd['NodeAliasPath'] if nid != 3 else '/about-the-shop'
    n += 1
    url_rows.append("(%d, '%s', N'en-US', %d, %s, '%s', 1, '2018-11-06T10:00:00')" % (
        n, 'a11a5000-0000-4000-8000-%012d' % (100 + nid), nid, sql(path), h(path)))
part5 = '''-- Every page of a type with ClassHasURL = 1 has one URL path per culture (here only en-US). Folders, the root and
-- therefore /Catalog, /Account and /Downloads have none. /About got the custom URL /about-the-shop (its old path is
-- in CMS_PageFormerUrlPath). PageUrlPathUrlPathHash is SHA-256 of the lower-case path here; readers should not rely on it.
SET IDENTITY_INSERT CMS_PageUrlPath ON;
INSERT INTO CMS_PageUrlPath (PageUrlPathID, PageUrlPathGUID, PageUrlPathCulture, PageUrlPathNodeID, PageUrlPathUrlPath, PageUrlPathUrlPathHash, PageUrlPathSiteID, PageUrlPathLastModified) VALUES
''' + ',\n'.join(url_rows) + ''';
SET IDENTITY_INSERT CMS_PageUrlPath OFF;

-- Former URLs that KX13 redirects with a 301: /About before the custom URL, and an article that was renamed.
INSERT INTO CMS_PageFormerUrlPath (PageFormerUrlPathUrlPath, PageFormerUrlPathUrlPathHash, PageFormerUrlPathCulture, PageFormerUrlPathNodeID, PageFormerUrlPathSiteID, PageFormerUrlPathLastModified) VALUES
(N'/About', '%s', N'en-US', 3, 1, '2018-11-06T10:00:00'),
(N'/Articles/Storing-Your-Kayak', '%s', N'en-US', 9, 1, '2018-07-03T10:00:00');

-- Alternative URLs (stored without the leading slash here; a reader should accept both forms):
-- /contact repeats the page's own path in lower case; /visit is a short URL; /catalog points at the brand list
-- because the folder /Catalog has no URL of its own.
INSERT INTO CMS_AlternativeUrl (AlternativeUrlGUID, AlternativeUrlDocumentID, AlternativeUrlSiteID, AlternativeUrlUrl, AlternativeUrlLastModified) VALUES
('a11a5000-0000-4000-8000-000000000001', 5,  1, N'contact', '2018-11-06T10:00:00'),
('a11a5000-0000-4000-8000-000000000002', 5,  1, N'visit',   '2018-11-06T10:00:00'),
('a11a5000-0000-4000-8000-000000000004', 11, 1, N'catalog', '2018-11-06T10:00:00');
GO
''' % (h('/About'), h('/Articles/Storing-Your-Kayak'))
# Linked node 29 is inserted after Part 5 in the source; add its URL path in Part 6 instead.
out = re.sub(r'-- /contact repeats the page.*?UPDATE CMS_Document SET DocumentUrlPath = N\'/about-the-shop\' WHERE DocumentID = 3;\nGO\n',
             lambda m: part5, out, count=1, flags=re.S)
out = out.rstrip('\n') + '''

-- The linked node has its own URL path.
INSERT INTO CMS_PageUrlPath (PageUrlPathGUID, PageUrlPathCulture, PageUrlPathNodeID, PageUrlPathUrlPath, PageUrlPathUrlPathHash, PageUrlPathSiteID, PageUrlPathLastModified)
VALUES ('a11a5000-0000-4000-8000-000000000129', N'en-US', 29, N'/Catalog/About-Link', '%s', 1, '2018-11-07T10:00:00');
GO
''' % h('/Catalog/About-Link')
out = out.replace('Part 5: aliases and URL paths', 'Part 5: URL paths, former URLs and alternative URLs')

# Safety checks: nothing of the K11 shape left
for bad in ['DocumentUrlPath', 'CMS_DocumentAlias', 'DocumentPageTemplateID', 'DocumentShowInSiteMap',
            'DocumentMenuItemHideInNavigation', 'DocumentExtensions', 'CMS_PageTemplate', "N'11.0'", 'CMSDefaultAliasPath']:
    assert bad not in out.split('-- Never point this script')[1], bad
open(sys.argv[2], 'w', encoding='utf-8').write(out)
print('documents:', len(docs), 'nodes:', len(nodes), 'url paths:', len(url_rows) + 1)
