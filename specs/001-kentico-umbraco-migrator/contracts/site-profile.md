# Contract: Site profile JSON

Site-specific rules live here, not in code (Constitution V). Only section-level paths and Kentico
class names appear; never content values (Constitution I). Record shapes:
[data-model.md](../data-model.md) section 2.

```jsonc
{
  "name": "sample",
  "ownHosts": ["kayaks.example", "www.kayaks.example"],
  "mediaRoot": "sample/media",                       // optional, overrides Kentico:MediaRoot
  "excludedPathPrefixes": ["/Account", "/Shop"],     // FR-006: page and descendants skipped
  "folderPaths": ["/Catalog"],                       // FR-007: template-less folder items
  "applicationRoutePrefixes": ["/search", "/cart"],  // links left as is, counted (FR-021)
  "notUploadedPaths": ["/Files/feed"],               // FR-013 / Q6: reported as host files
  "types": [
    {
      "kenticoClass": "CMS.MenuItem",
      "targetAlias": "contentPage",
      "targetName": "Content page",
      "hasTemplate": true,
      "allowedChildren": ["contentPage"],
      "fields": [
        { "source": "doc:DocumentName", "target": "title", "editor": "TextBox", "group": "Content" },
        { "source": "region:first", "target": "bodyText", "editor": "RichText", "group": "Content" },
        { "source": "region:rest", "target": "additionalContent", "editor": "RichText", "group": "Content" }
      ]
    },
    {
      "kenticoClass": "CMS.MenuItem",
      "pathOverride": "/Articles",
      "targetAlias": "articleList",
      "targetName": "Article list",
      "hasTemplate": true,
      "allowedChildren": ["article"],
      "fields": [ { "source": "region:first", "target": "bodyText", "editor": "RichText", "group": "Content" } ]
    }
  ],
  "reparent": [
    {
      "kenticoClass": "DEMO.Brand",
      "newParentPath": "/brands",
      "urlNameFrom": "NodeAlias",
      "oldRoutePattern": "/brand-search/{Name}"
    }
  ],
  "unlinkedRows": [
    { "kenticoClass": "DEMO.Brand", "nameField": "Name", "parentPath": "/brands", "publish": false }
  ],
  "settingsFolder": { "path": "/Settings", "name": "Settings" },   // optional: tool-owned hidden folder for lookup data
  "placements": [                                                  // optional: move a page with everything below it
    { "path": "/Listings/Search-Featured", "newParentPath": "/", "urlName": "search-featured" },
    { "path": "/Listings/ListingCategory", "newParentPath": "/Settings" }
  ],
  "pageBuilderTextWidgets": [                                      // optional, Kentico Xperience 13 only
    { "type": "KayakShop.Widget.Text", "property": "text" }
  ],
  "iisConfig": "old-site/web.config",                              // optional, overridden by Kentico:IisConfig
  "siteRoot": "old-site",                                          // optional, overridden by Kentico:SiteRoot
  "culture": "en-US"                                               // optional: the culture to migrate from a multilingual site
}
```

## Field `source` syntax

| Form | Meaning |
|---|---|
| `<Column>` | Column of the coupled table |
| `doc:<Column>` | Column of `CMS_Document` (`DocumentName`, `DocumentPageTitle`, ...) |
| `region:first` / `region:rest` | First editable region / remaining regions joined in order (Kentico 13: text widgets, see below) |
| `sku:<Column>` | Column of the linked `COM_SKU` row |
| `attachments:<Column>` | Attachment group field as a multi-media picker in attachment order |
| `file:<Column>` | Single file field as a single media picker |

## `editor` values

`TextBox`, `TextArea`, `RichText`, `Integer`, `Decimal`, `TrueFalse`, `DateTime`, `Tags`,
`MediaSingle`, `MediaMultiple`, `DropDown` (options taken from the Kentico field definition).

## `placements` and `settingsFolder`

A placement moves the page at `path` (a source alias path, for example a container such as a brand list) under `newParentPath`
together with everything below it. `newParentPath` is the path of another planned page, the `settingsFolder` path, or `/` for the
top level (below the home page, whose URL segment Umbraco hides). `urlName`, when given, replaces the URL name of the moved
page, so a container can be served at a chosen top-level URL (`/search-featured/<alias>` in the reference profile). A
`reparent` rule still decides the parent of a class of pages; a placement decides the parent of one page. Only a placement can
name the settings folder as a parent (a `reparent` rule or `unlinkedRows` entry cannot), a placement path must be a source
page, not an unlinked row, and a page can be placed only once (a second placement of the same path is a plan error). The settings folder `path` must start with `/` and have exactly one non-empty segment without whitespace, such as `/Settings`.

`settingsFolder` makes the tool create one folder (`contentFolder`, no template, published, `umbracoNaviHide` and
`hideFromSitemap` set) at the top level, sorted after the source pages. Its `path` is only the name placements use to address it;
it must not be the path of a source page. Its key is derived from the path, so re-runs find it.

## `pageBuilderTextWidgets` (Kentico Xperience 13)

A Kentico Xperience 13 page keeps its text in Page Builder widgets (`CMS_Document.DocumentPageBuilderWidgets`), not in
editable regions. Each entry names a widget `type` and the `property` of the widget that holds its HTML; both are matched
without regard to case. Every such widget on a page becomes one region, in page order (editable areas, sections, zones,
widgets), so `region:first` and `region:rest` work as on Kentico 11. Only the first variant of a personalised widget is read
(the one shown without a condition). Other widgets are not migrated. When the list is empty, every string property of a widget
that contains an HTML tag becomes a region. The Kentico 11 reader ignores the list.

## `culture`

Kentico can keep a page in several cultures; Umbraco receives one (invariant) version of each page. A site with one culture needs
no key. For a site with more than one, `culture` names the one to migrate (for example `en-US`, matched without regard to case);
without it the run stops before anything is written and names the cultures it found. Pages that exist only in other cultures are
not migrated, and the report counts them in a warning. Moving several cultures into Umbraco language variants is not supported.

## `iisConfig` and `siteRoot`

`iisConfig` is the `web.config` of the old site. Enabled permanent redirects and rewrites are imported; each old URL that ends at a
migrated page is added to that page and registered with the reason `iis-rule`. The first rule for a URL wins, as in IIS. A URL that a
migrated page already has is never taken from it: when the rule leads to another page this is reported. Links in rich text to an
imported URL are rewritten like links to any old URL. What is not imported is a skipped item of category `iis rule` (identifier: rule
name; old path: the pattern, or the URL when one URL of a rule is meant). Query strings are passed on
(IIS does the same by default), also for a rule with `appendQueryString="false"`. A `web.config` in a subfolder and the server's
`applicationHost.config` are not read; `report.md` has a section "IIS rules" that says so in every run. The file is
parsed without DTDs, and an XML error names the line only, because the file can hold connection strings.

`siteRoot` is the folder IIS served (for Kentico Xperience 13 the `wwwroot` of the live site application). Links in the file system are
not followed. Left out are top-level folders of Kentico, ASP.NET and builds, the media root, names that start with a dot (except
`.well-known`), settings files and every extension that is not static content.

## Fixed behaviour not configurable

SEO, navigation and migration compositions are added to every page type (MAPPING.md 2.1); every
page gets `umbracoUrlName` from its node alias unless a reparent rule says otherwise.

## Validation

Load-time (`SiteProfile.Load`, any problem is an `InvalidDataException`, exit code 2): unreadable
file or invalid JSON, a key the profile does not know (the error names it, so a misspelled key cannot turn a rule off), missing or empty required values (`name`, `kenticoClass`, `targetAlias`,
`source`, `target`, `editor`, `newParentPath`, `urlNameFrom`, `nameField`, `parentPath`, placement `path` and
`newParentPath`, settings folder `path` and `name`), a settings folder `path` that is not `/` plus exactly one segment without whitespace, null list
entries, an unknown `editor` value, a `target` alias that repeats within a type.

Plan-time (`PlanBuilder`, reported as a `PlanIssue` with severity `error`, exit code 2, nothing is
written): a `kenticoClass` unknown to the source, a path in `newParentPath`/`parentPath` or a placement
`path`/`newParentPath` that does not resolve to a planned item, a second placement of the same `path`, a settings folder path that is a source page, a parent chain (re-parenting or a placement) that leads back to the page itself.
