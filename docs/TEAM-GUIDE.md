# Sitecore → Optimizely Migrator: Team Guide

A practical guide for the team: what the tool does, how it works, which options to tick for each kind of migration, and how to check the result.

> **Golden rules**
> 1. **Always do a Dry run first**, read the report, and only then run for real.
> 2. **Sitecore is production.** The tool only reads from Sitecore, but don't run many big jobs at the same time.
> 3. **One person migrates a page at a time.** Two machines migrating the same page create duplicate blocks (see [ID map](#6-the-id-map-very-important)).
> 4. **The tool never deletes anything** in the CMS. Clean-up is done by hand in the CMS.
> 5. Keep `Config/*.secrets.json` private. Never commit them or paste them in chat.

---

## Contents
1. [What the tool does](#1-what-the-tool-does)
2. [Features](#2-features)
3. [How a migration works (process)](#3-how-a-migration-works-process)
4. [Setup (one time)](#4-setup-one-time)
5. [The screen: every option explained](#5-the-screen-every-option-explained)
6. [The ID map (very important)](#6-the-id-map-very-important)
7. [Scenarios: which options to tick](#7-scenarios-which-options-to-tick)
8. [Reading the report](#8-reading-the-report)
9. [Common messages and what to do](#9-common-messages-and-what-to-do)
10. [Content-type mapping](#10-content-type-mapping)
11. [Test cases](#11-test-cases)
12. [Useful GraphQL queries](#12-useful-graphql-queries)
13. [Checklist per page](#13-checklist-per-page)

---

## 1. What the tool does

It copies content from **Sitecore** (a path such as `/sitecore/content/Ricoh/RA/home/Workflow and Automation`) into **Optimizely CMS SaaS**:

| Sitecore | Optimizely |
|---|---|
| Page items | Pages (BlogPage, ListingPage, folderPage, Page, …) |
| Data-folder items (Banner, Text, Card, Link List, …) | Blocks (shared blocks in Shared Blocks folders) |
| Folders | Folders (SysContentFolder) |
| Media library images / PDFs | **DAM** assets, referenced from the CMS |
| Links, images, references between items | CMS references, patched after everything exists |

Each Sitecore **template** is mapped 1:1 to a CMS **content type**, and each Sitecore **field** to a CMS **property**, in `src/Config/mappings/content-types.json`.

---

## 2. Features

| Feature | What it gives you |
|---|---|
| **Dry run** | Shows what would happen. Nothing is written to the CMS. |
| **1:1 template → content type mapping** | 121 Sitecore templates mapped. Unmapped templates are skipped and listed in the report. |
| **DAM-first media** | Images and PDFs are uploaded to the Optimizely DAM (with *Sitecore Path* and *Sitecore GUID* attributes) and reused if already there. Optionally mirrors the Sitecore media folders. |
| **Waits for the DAM** | A just-uploaded image or PDF isn't known to the CMS for a few seconds. The tool waits and retries (4 × 5 s). If it's still unknown, it saves without it and notes it, and a re-run fills it. |
| **Re-runnable (idempotent)** | Items already migrated are **updated in place, under the same key**. Nothing is duplicated. |
| **Keeps CMS-only data** | An update changes only the mapped fields. Styles the team set in the CMS (bar colour, border, background, font colour, alignment, margins, display settings…) are **kept**. An empty Sitecore field never blanks a CMS value. |
| **Reuses existing items** | An untracked item with the same name and type in the target folder is reused instead of creating a second one. |
| **Data blocks into page folders** | Puts each page's blocks in a Shared Blocks folder chain that mirrors Sitecore (e.g. `Customer stories / 2016 / 01 / 20 / Westpac`). |
| **Also migrate the pages** | With the option above, also creates or updates the pages under their parent page, while the blocks stay in their folders. |
| **Container is this page** | Migrate into a page that already exists in the CMS (e.g. *About Ricoh*), without creating it again. |
| **Single item / First level children** | Migrate just one item, or only the direct children of an item. |
| **Skip GUIDs** | Skip specific items and everything below them. |
| **Dropdown matching** | Sitecore colour values are matched to the CMS options (`#ffffff` = `#fff`, case ignored). A value the CMS doesn't have is left empty and reported. |
| **Publish after migration / Publish migrated** | Publishes what was created or updated (folders and DAM files aren't published). |
| **Scan components** | Lists the component templates in a page's Data folder and the CMS type each maps to. Use it before migrating a new page to find unmapped templates. |
| **Validate mapping** | Checks the mapping file, and that the CMS types and properties exist. |
| **Report (CSV)** | One row per item: status, template, CMS type, CMS key, path and notes. |

---

## 3. How a migration works (process)

```
 Sitecore path ──► read item tree (+ template fields)
                      │
                      ▼
   Pass A  MEDIA      images / PDFs → upload to DAM (or reuse) → DAM reference
                      │
                      ▼
   Pass B  CONTENT    for each item, parents first:
                        template mapped?  no → Skipped (unmapped)
                        already in ID map? yes → UPDATE (same key, CMS-only values kept)
                                           no  → same name+type in folder? → reuse
                                                 else → CREATE
                        decide the container (parent page / page folder / container key)
                      │
                      ▼
   Pass C  REFERENCES links / references to items created in this run are patched in
                      │
                      ▼
   Pass D  PUBLISH    (if "Publish after migration" is ticked)
                      │
                      ▼
   Report (CSV) + log file
```

Where things are stored on your PC:

| What | Where |
|---|---|
| ID map (Sitecore item → CMS key) | `%LOCALAPPDATA%\SitecoreToOptiMigrator\idmap.db` |
| Log files | `%LOCALAPPDATA%\SitecoreToOptiMigrator\logs\migrator-YYYYMMDD.log` |
| Reports | Wherever you save them with **Export report** (usually Downloads) |

---

## 4. Setup (one time)

1. Install the **.NET 8 SDK**.
2. Ask the project lead for the three secrets files and put them in `src/Config/` (never commit them):
   - `sitecore.secrets.json`: Sitecore username/password
   - `optimizely.secrets.json`: CMS API Client ID/secret
   - `cmp.secrets.json`: DAM (CMP) Client ID/secret and folder ID
3. Build and start the app:
   ```powershell
   cd E:\Optimizely-S\Sitecore-to-Optimizely-Migrator\src
   dotnet build
   dotnet run --project Migrator.App
   ```
4. Press **Test Sitecore**, **Test Optimizely** and **Test DAM**. All three must succeed.

> After someone changes the code or the mapping file, **close the app and build again** before your next run.

---

## 5. The screen: every option explained

### Connections (normally leave as they are)
| Field | Use |
|---|---|
| Base URL / API key / Transport / Auth mode | Sitecore CM connection. Keep the defaults. |
| Database | `web` (published content). |
| Language / Locale | `en` |
| Upload media to DAM first | ☑ Keep ticked. |
| Mirror Sitecore media library folders | ☑ Puts DAM files in folders such as `RA/Files/PDFs`. |

### Paths
| Field | Meaning |
|---|---|
| **Sitecore path** | The Sitecore item to start from, e.g. `/sitecore/content/Ricoh/RA/home/insights`. |
| **Opti container key** | The 32-character key of the CMS page or folder where the content goes. Find it with GraphQL ([section 12](#12-useful-graphql-queries)). |
| **Target label** | Optional note stored in the ID map. |
| **Skip GUIDs** | Comma-separated Sitecore item IDs to skip, together with everything below them. |

### Scope options
| Option | Tick it when |
|---|---|
| ☐ **Single item only** | You want **only** the item at the Sitecore path, no children. |
| ☐ **First level children** | You want only the **direct children** of the path item, not the item itself and nothing deeper. |
| ☐ **Container is this page** | The container key **is** the CMS page for the Sitecore path item (it already exists). The item isn't created again; its sub-pages go directly under it. |
| ☐ **Data blocks into page folders** | You are migrating the **blocks** of a page (and its sub-pages) into **Shared Blocks** folders. The container is the matching Shared Blocks folder. Pages are not touched. |
| ☐ **Also migrate the pages** | Only together with the option above: also creates or updates the pages under their parent page. The parent page must already be in the CMS. |

### Run options
| Option | Recommended |
|---|---|
| **Dry run** | ☑ First run. Untick for the real run. |
| **Continue on error** | ☑ One failing item doesn't stop the run. |
| **Overwrite existing items** | ☑ To update items already migrated with the latest Sitecore values. ☐ to only add new items. |
| **Publish after migration** | ☑ If the content should be live. |

### Buttons
| Button | Does |
|---|---|
| **Scan components** (+ *Include sub-pages*) | Lists the templates in the Data folder(s) and their CMS mapping. Run it before migrating a new page. |
| **Validate mapping** | Checks the mapping file against the CMS. |
| **Start migration** / **Cancel** | Runs or stops the migration. |
| **Export report** | Saves the CSV report. Always export it after a run. |
| **Publish migrated** | Publishes items already migrated under the Sitecore path (from the ID map). |

---

## 6. The ID map (very important)

The ID map remembers **which Sitecore item became which CMS item**. That is how a re-run **updates** instead of creating again.

- It is stored **on each PC**: `%LOCALAPPDATA%\SitecoreToOptiMigrator\idmap.db`.
- **Machine A doesn't know what machine B migrated.** If two people migrate the same page from two PCs, the second PC creates **duplicates** (the tool reuses a same-name, same-type item in the **same folder**, but can't help when names or folders differ).

**Team rules:**
1. Agree who migrates which section, and keep re-runs of a section on the **same PC**.
2. Before taking over a section from someone else, ask them for a **copy of their `idmap.db`** (close the app first; back up yours before replacing it).
3. Never delete `idmap.db`. Before changing it, copy it to `idmap.before-<reason>-<date>.db`.

---

## 7. Scenarios: which options to tick

> In every scenario: run it as a **Dry run** first, check the report ([section 8](#8-reading-the-report)), then run for real.

### Quick decision table

| I want to… | Sitecore path | Container key | Tick |
|---|---|---|---|
| **A.** Migrate a page that doesn't exist in the CMS yet, with its sub-pages and blocks | the page | parent page in CMS | Overwrite, Publish |
| **B.** Migrate into a page the team already created in the CMS | the page | **that** CMS page | **Container is this page**, Overwrite, Publish |
| **C.** Migrate only one item (page or block) | the item | its parent page/folder | **Single item only**, Overwrite, Publish |
| **D.** Migrate only the direct sub-pages | the parent page | the CMS parent page | **First level children**, Overwrite, Publish |
| **E.** Migrate a page's blocks into Shared Blocks folders (pages already made by the team) | the page | its **Shared Blocks folder** | **Data blocks into page folders**, Overwrite, Publish |
| **F.** Like E, and also create the pages (e.g. insights articles) | the section page | its **Shared Blocks folder** | **Data blocks into page folders** + **Also migrate the pages**, Overwrite, Publish |
| **G.** Migrate a global Data folder (e.g. Recommended Resources, Search Configuration) | the Data folder | the CMS folder | Overwrite, Publish |
| **H.** Re-run to refresh existing blocks (images / PDFs / new Sitecore text) | same as the first run | same as the first run | **same options as the first run** + Overwrite |
| **I.** Only publish what was migrated before | the path | (any) | press **Publish migrated** |
| **J.** Skip some items | as above | as above | put their GUIDs in **Skip GUIDs** |

### A. New page with its sub-pages
*Example: a section the CMS doesn't have yet.*
- Sitecore path: `/sitecore/content/Ricoh/RA/home/<Section>`
- Container: the CMS **parent** page (e.g. Home)
- ☑ Overwrite ☑ Publish ☑ Continue on error, all other options ☐
- Result: the page and its sub-pages are created, and the blocks are created and placed on the pages.

### B. Page already exists in the CMS (made by the team)
*Example: About Ricoh exists in the CMS; migrate its content and sub-pages into it.*
- Sitecore path: `/sitecore/content/Ricoh/RA/home/About Ricoh`
- Container: the **About Ricoh** CMS page key
- ☑ **Container is this page** ☑ Overwrite ☑ Publish
- Result: About Ricoh isn't created again. It is updated, and its sub-pages go under it.

### C. One item only
*Example: re-do one Banner, or only the Download page.*
- Sitecore path: the item, e.g. `.../Workflow and Automation/Data/Card Partners`
- Container: where it lives in the CMS (its folder or page)
- ☑ **Single item only** ☑ Overwrite ☑ Publish

### D. Direct children only
- Sitecore path: the parent, e.g. `/sitecore/content/Ricoh/RA/home/Contact Us`
- Container: the CMS Contact Us page
- ☑ **First level children** ☑ Overwrite ☑ Publish

### E. Blocks into Shared Blocks page folders (team already built the pages)
*Example: Workflow & Automation, where the team placed the blocks on the pages.*
- Sitecore path: `/sitecore/content/Ricoh/RA/home/Workflow and Automation`
- Container: Shared Blocks → **Workflow & Automation** folder key
- ☑ **Data blocks into page folders** ☐ Also migrate the pages ☑ Overwrite ☑ Publish
- Result: a folder per sub-page (`Business Applications / Procure-to-Pay`, …). Blocks are created or updated there. **Pages aren't touched**, so the team's layout stays.
- ⚠ The folder names come from the Sitecore page **display names**. If a CMS folder was named differently (e.g. "and" instead of "&"), the tool creates a new folder and moves those blocks into it. Check the dry-run report's "Shared block in folder '…'" notes against the CMS tree, and rename the CMS folder if needed.

### F. Blocks in folders + create the pages (bucketed sections such as insights)
*Example: insights, which has 57 articles in year/month/day buckets.*
- Sitecore path: `/sitecore/content/Ricoh/RA/home/insights`
- Container: Shared Blocks → **insights** folder key
- ☑ **Data blocks into page folders** ☑ **Also migrate the pages** ☑ Overwrite ☑ Publish
- Result: the year/month/day pages and the articles go under **Home → insights** (found through the ID map). The blocks go into `Shared Blocks / insights / 2023 / 04 / 13 / <article>`.
- The section page itself (insights) must already be in the CMS and in your ID map. If the report says *"its parent page … is not in the CMS, so the page has nowhere to go"*, migrate or link the parent first.

### G. Global Data folders
| Data folder | Sitecore path | Notes |
|---|---|---|
| Recommended Resources | `/sitecore/content/Ricoh/RA/Data/2x Recommended Resources Folder` | Run **after** the article pages exist (F), otherwise *Articles* stays empty. |
| Search Configuration | `/sitecore/content/Ricoh/RA/Data/Search Configuration` | Maps to `MvpSearchResults`. |
| Store | `/sitecore/content/Ricoh/RA/Data/RA Store Folder` | Maps to `Store`. |
| Logo Carousel | `/sitecore/content/Ricoh/RA/Data/2x Logo Carousel Folder` | Images are a Content Reference list (DAM allowed). |

Tick ☑ Overwrite ☑ Publish; all other options ☐. The container is the matching CMS folder.

### H. Re-run to refresh
Use **exactly the same** path, container and options as the first run, with ☑ Overwrite.
- Existing items are updated in place; nothing is duplicated or deleted.
- Mapped fields get the Sitecore value. **Styles and other CMS-only values are kept.**
- If the team changed the **text** of a mapped field in the CMS, a re-run puts the Sitecore text back. Tell the team, or use **Single item only** to re-run just the blocks you need.

### Order matters
1. Parent pages before child pages.
2. Pages (or *Also migrate the pages*) before blocks that **link to** those pages (e.g. Recommended Resources → articles).
3. Media is handled automatically in the same run.

---

## 8. Reading the report

Export the report after every run and open it in Excel.

| Status | Meaning | Action |
|---|---|---|
| **DryRun** | Would be created/updated (dry run). If **OptiKey** is filled, it already exists and will be **updated**; if empty, it will be **created**. | Check that empty keys are expected. |
| **Created** | New item made in the CMS. | — |
| **Updated** | Existing item updated, same key. | — |
| **Skipped** | Not migrated: unmapped template, folder, child item saved inside its parent, or excluded by an option. | Check the reason (next table). |
| **Failed** | Error from the CMS. | See [section 9](#9-common-messages-and-what-to-do). |

**Normal skips (no action):** `Page Data` / `Data` / `Node` folders · `… Item` rows saved inside their parent block (Accordion Ricoh Item, Card Why Ricoh Item, Callout Percentage, Carousel Split Width Hero, Icon Mirror) · pages in "Data blocks into page folders" mode · the section page itself.

**Before the real run, check that:**
- `Failed` = 0
- no unexpected rows with an empty **OptiKey** (they would create new items)
- the "Shared block in folder '…'" names match the CMS folders (scenarios E and F)
- there's no "Skipped unmapped template" for content you need (if there is, ask for a mapping)

---

## 9. Common messages and what to do

| Message in report | Why | What to do |
|---|---|---|
| `Skipped unmapped template 'X'` | No mapping for that template. | Run **Scan components**; ask for the template to be mapped (section 10). |
| `Left out references the CMS still did not have after 4 wait(s)…` | A DAM image was still being indexed. | **Re-run** the same thing; it fills in. |
| `Left out 'buttonLink': the CMS still did not have the linked file…` | Same, for a PDF link. | Re-run. |
| `'#517D32' is not one of the CMS options, so it was left empty` | The CMS dropdown doesn't have that Sitecore value. | Add the value to the CMS dropdown, or ask for the value to be mapped; then re-run. |
| `Left out N DAM image(s) from 'x': the CMS does not allow DAM assets in a content area` | The CMS property is a content area. | Ask the CMS developer to change it to a **Content Reference list**, then re-run. |
| `Left out 'x': the CMS content type does not have this property` | The mapping names a property that isn't in the CMS type. | Add the property in the CMS or fix the mapping. |
| `Duplicate: another X 'name' … is not tracked; delete the one you do not want` | Two blocks with the same name in one folder (often from another PC). | Check which one the page uses; delete the other in the CMS. |
| `Used the X already in … instead of moving …` | An untracked twin already in the target folder was reused. | Nothing; check the old copy isn't used, then delete it. |
| `its parent page … is not in the CMS, so the page has nowhere to go` | *Also migrate the pages*: the parent page isn't migrated or known. | Migrate the parent first (or get the ID map that has it). |
| `Failed … (400) … references content that no longer exists` | A referenced item was deleted in the CMS. | Re-run; the tool leaves out the broken link. If it persists, report it. |
| `Moved from <key> to <key>` | The item was in the wrong place and was moved under its correct parent. | Check it in the CMS. |

Detailed errors are in the log file: `%LOCALAPPDATA%\SitecoreToOptiMigrator\logs\`.

---

## 10. Content-type mapping

File: `src/Config/mappings/content-types.json` (121 templates).

```json
{
  "sitecoreTemplateId": "{A62C7E69-0986-4605-A258-D7BEEB8509AD}",
  "sitecoreTemplateName": "Card Partners",
  "optimizelyContentType": "CardPartners",
  "createAs": "component",
  "fields": [
    { "sitecore": "Title",  "optimizely": "title",      "kind": "string" },
    { "sitecore": "Images", "optimizely": "logoImages", "kind": "mediaList" }
  ]
}
```

- `createAs`: `page`, `component` (block) or `folder`.
- Common `kind` values:

| kind | For |
|---|---|
| `string`, `richText`, `number`, `boolean`, `dateTime` | Plain values |
| `link`, `urlLink` | General links (internal, external, media, mailto) |
| `media` | One image → DAM reference |
| `mediaList` | Several images → Content Reference list (DAM allowed) |
| `mediaContentArea` | Images → content area (DAM images not allowed; left out) |
| `dropdown` | Matched to the CMS options |
| `contentReference`, `contentReferenceList` | References to other items |
| `childContent`, `childComponents` | Child items saved inside the block (e.g. accordion items) |

**Before changing the mapping:** copy the file to `mappings/backup/content-types.before-<change>.json`, run **Validate mapping**, and rebuild the app.

---

## 11. Test cases

### 11.1 Automated tests (developers)

```powershell
cd E:\Optimizely-S\Sitecore-to-Optimizely-Migrator\src
dotnet test Migrator.Tests
```
There are 200 tests. One old test (`SkipChildrenTests.Customer_story_in_a_bucket…`) is a known failure: it expects `Page`, but Customer Story pages now map to `BlogPage`.

| Area | Test files | What is checked |
|---|---|---|
| DAM media | `DamMigrationTests`, `DamFolderResolverTests`, `DamMediaLinkTests`, `ContentReferenceDamTests`, `RichTextMediaLinksTests`, `GalleryImageTests` | Upload to the DAM or reuse; folder mirroring; images/PDF links in fields and rich text. |
| DAM timing | `MissingReferenceRetryTests`, `StaleReferenceTests` | Waits for new DAM files, then saves without them; "no longer exists" handling. |
| Re-runs / no duplicates | `ExistingItemReuseTests`, `ExistingTwinTests` | Update in place, reuse of same-name items, duplicate note. |
| **Keeps CMS styles** | `UpdateKeepsCmsValuesTests` | An update keeps unmapped properties and display settings and changes only mapped fields. |
| Scope options | `SkipChildrenTests`, `FirstLevelChildrenTests`, `SourceIsContainerTests`, `SkipItemTests`, `SubtreeWalkTests` | Single item, first level, container is this page, Skip GUIDs. |
| Page folders | `PageFoldersTests`, `PageFoldersWithPagesTests` | Folder chain mirroring Sitecore; pages under their parent; skip when the parent is missing. |
| Lists and children | `ChildItemListTests`, `ContentListFieldTests`, `LinkListFolderTests`, `SelectedComponentsTests`, `RelatedProductItem*Tests` | Child items, link lists, related products. |
| Page layout | `PageLayoutMigrationTests`, `SitecoreLayoutTests` | Components placed on the page from Sitecore renderings. |
| Dropdowns | `DropdownChoiceTests`, `DropdownTransformerTests` | `#ffffff` = `#fff`, unknown value left empty. |
| Links / publish | `MissingPageLinkTests`, `PublishAndRedirectTests`, `PassCEfficiencyTests` | Links to pages, publishing, reference patching. |
| Other | `PageDataScannerTests`, `KnowledgeTemplateMappingTests`, `TransientRetryHandlerTests` | Scanner, mapping, HTTP retries. |

### 11.2 Manual test scenarios (team, on the Test2 CMS)

| # | Scenario | Steps | Expected result |
|---|---|---|---|
| T1 | Connections | Press Test Sitecore / Optimizely / DAM | All three succeed. |
| T2 | Dry run writes nothing | Scenario A with ☑ Dry run | Report shows `DryRun` rows; nothing new in the CMS. |
| T3 | New page | Scenario A, real run | Page, sub-pages and blocks created; images visible; report `Created`, 0 Failed. |
| T4 | Re-run doesn't duplicate | Repeat T3 | All rows `Updated`, same keys, no new items in the CMS. |
| T5 | **Styles kept** | Set a style (e.g. Main Heading bar colour) in the CMS, then re-run with Overwrite | Style still there; Sitecore text updated. |
| T6 | Container is this page | Scenario B | Page not duplicated; sub-pages under it. |
| T7 | Single item | Scenario C on one block | Only that block in the report. |
| T8 | First level children | Scenario D | Only direct children in the report. |
| T9 | Page folders | Scenario E on a section | One folder per sub-page; pages untouched. |
| T10 | Page folders + pages | Scenario F on a bucketed section (dry run) | Pages planned under the real section page; blocks in folders. |
| T11 | Skip GUIDs | Put a block's GUID in Skip GUIDs | That block and its children are skipped. |
| T12 | Unmapped template | Migrate a folder containing an unmapped template | `Skipped unmapped template '…'`; the rest is migrated. |
| T13 | DAM reuse | Migrate two pages that use the same image | One DAM asset, used by both. |
| T14 | PDF link | Migrate a block with a PDF button | Button links to the DAM PDF (re-run if it was left out). |
| T15 | Dropdown colour | Block with `#ffffff` text colour | CMS shows `#fff`. |
| T16 | Publish migrated | Run without Publish, then press Publish migrated | Items are published. |

---

## 12. Useful GraphQL queries

In the CMS, open **GraphiQL** from the `</>` icon in the left menu (Optimizely Graph).

**Find a page key by name**
```graphql
query PageByName {
  _Page(where: { _metadata: { displayName: { contains: "insights" } } }) {
    items { _metadata { key displayName url { default } types } }
  }
}
```

**Find a Shared Blocks folder key by name**
```graphql
query FolderByName {
  _Folder(where: { _itemMetadata: { displayName: { startsWith: "Workflow & Automation" } } }) {
    items {
      _itemMetadata { displayName key }
      _metadata { key path url { default } }
    }
  }
}
```
`path` lists the keys from the root down, so you can check that the folder is the one you expect.

---

## 13. Checklist per page

1. ☐ Agree with the team who migrates this section (one PC per section).
2. ☐ **Scan components** with *Include sub-pages*: every template is mapped?
3. ☐ Find the container key with GraphQL.
4. ☐ Pick the scenario ([section 7](#7-scenarios-which-options-to-tick)) and tick the options.
5. ☐ **Dry run** → Export report → check Failed = 0, empty OptiKeys, and folder names.
6. ☐ Real run → Export report.
7. ☐ Check in the CMS: pages, blocks, images, PDF links, colours.
8. ☐ Rows with "Left out … after 4 waits" → re-run once.
9. ☐ Note any "Duplicate" rows and clean them up in the CMS.
10. ☐ Save the report in the team folder with the section name and date.
