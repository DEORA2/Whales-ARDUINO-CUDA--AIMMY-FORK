# Community models and configs

Whales users can share YOLO models (`.onnx`) and Whales configs (`.cfg`). Shared files show up in two places:

- **In Whales:** Models page → **Community** tab, with search and a game filter. One click downloads a file into
  `bin\models` or `bin\configs`.
- **On the website:** [whales.raggy.cc/community.html](https://whales.raggy.cc/community.html), with a download
  link and the SHA-256 of every file.

Everything lives on GitHub, in this repository. There is no server of our own.

## Where things are

| What | Where |
| --- | --- |
| The list | `catalog.json` at the root of the **`community` branch** |
| Model files and most configs | Assets of the **release tagged `community`** |
| Small configs (optional) | `configs/` on the `community` branch |
| Format | [`catalog.schema.json`](catalog.schema.json) (JSON Schema) |
| Starter list | [`catalog.json`](catalog.json) in this folder (empty) |
| Adding a file | [`tools/Add-CommunityEntry.ps1`](../tools/Add-CommunityEntry.ps1) |
| Submissions | The issue form [Share a model or config](../.github/ISSUE_TEMPLATE/community-submission.yml) |

The branch and the release tag have the same name, so every address uses `refs/heads/community` for the branch:

- Whales reads `https://raw.githubusercontent.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/refs/heads/community/catalog.json`
  (`AppInfo.CommunityCatalogUrl`).
- The website reads `https://api.github.com/repos/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/contents/catalog.json?ref=refs/heads/community`.

A plain `community` would be ambiguous once both exist, and git resolves an ambiguous name to the tag, which
doesn't have the latest list.

## The catalog

```json
{
  "schema": 1,
  "updated": "2026-12-12T18:00:00Z",
  "entries": [
    {
      "id": "fortnite-body",
      "kind": "model",
      "file": "Fortnite Body by Someone.onnx",
      "title": "Fortnite body",
      "game": "Fortnite",
      "author": "Someone",
      "description": "Body boxes, trained on 4,000 screenshots.",
      "size": 12238185,
      "sha256": "<64 hex characters>",
      "url": "https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases/download/community/Fortnite.Body.by.Someone.onnx",
      "minAppVersion": "2.6.7",
      "model": { "imageSize": 640, "classes": ["enemy"] }
    },
    {
      "id": "fortnite-soft-aim",
      "kind": "config",
      "file": "Fortnite soft aim.cfg",
      "title": "Fortnite soft aim",
      "game": "Fortnite",
      "size": 693,
      "sha256": "<64 hex characters>",
      "url": "https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases/download/community/Fortnite.soft.aim.cfg",
      "config": { "modelId": "fortnite-body" }
    }
  ]
}
```

- `schema` is 1. Readers ignore fields they don't know, so optional fields can be added any time. Raise `schema`
  only for a change older Whales versions can't handle; they then say "needs a newer Whales" instead of guessing.
- `file` is the name Whales saves the file as. `url` is where it comes from (the release asset name can differ,
  because GitHub turns spaces into dots).
- `size` and `sha256` are of the exact bytes at `url`.
- `minAppVersion` (optional): older versions show the entry but don't download it.
- `model.imageSize` or `model.dynamic`, and `model.classes`, are shown in the list. `config.modelId` names the
  catalog model a config was made for.

## What Whales checks

Before it shows an entry, Whales (`Aimmy2/Other/CommunityCatalog.cs`) and the website check that:

- `id` is 1-64 lowercase letters, digits or dashes, and unique;
- `file` is a plain file name (no folders, no characters Windows refuses, not a device name like `CON`), ends in
  `.onnx` for a model or `.cfg` for a config, and is used once per kind;
- `url` is https on `github.com`, `raw.githubusercontent.com`, `objects.githubusercontent.com` or
  `release-assets.githubusercontent.com`;
- `sha256` is 64 hex characters, and `size` is between 1 byte and 512 MB (models) or 256 KB (configs).

Entries that fail are left out. When it downloads (`Aimmy2/Other/CommunityDownloader.cs`), Whales:

1. follows GitHub's redirects only to the hosts above, over https;
2. streams the file to `<name>.part`, stopping if it grows past the listed size;
3. checks the size and the SHA-256, and deletes the `.part` file if either doesn't match;
4. for a config, removes the settings that belong to the user's own PC (`Mouse Movement Method`,
   `Sketch Board Port`, `Sketch Control`, `RP2350 Control`, `RP2350 Host Pin`, `Screen Capture Method` and the
   selected display), drops keys Whales doesn't know, and gives every value the type Whales expects (exclusion
   zones and the custom path are read and written back in Whales' own format, never cut short);
5. only then renames it into `bin\models` or `bin\configs`. It never overwrites a file that is already there: when a
   different file has the entry's name, the Community tab saves the download as `<name> (community).onnx` (or
   `.cfg`) instead.

The Community tab shows **In your library** only for a file it downloaded itself (it notes the entry and the file
name in `bin\cache\community-downloads.json`) or a file with the entry's name, size and SHA-256. Another file that
just has the same name, such as the user's own `best.onnx`, doesn't count.

The Aimmy repository tabs (Aimmy Models, Aimmy Configs) use the same downloader. Aimmy has no checksums, so those
downloads are checked against the size GitHub lists for the file.

## One-time setup

Run these once, from a clone of the repository, with the [GitHub CLI](https://cli.github.com/) signed in
(`gh auth login`):

```powershell
# 1. The community branch, with only the starter catalog on it (--orphan starts it with no files)
git switch --orphan community
git checkout Aimmy-V2-CUDA -- community/catalog.json
git mv community/catalog.json catalog.json
git commit -m "Community catalog"
git push origin refs/heads/community:refs/heads/community
git switch Aimmy-V2-CUDA

# 2. The release that holds the files, as a pre-release (see below)
gh release create community --repo DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK --target community --prerelease `
  --title "Community models and configs" `
  --notes "Files listed in the Whales Community tab and on https://whales.raggy.cc/community.html. Get them from there: the list has every file's SHA-256."

# 3. The label the issue form puts on submissions
gh label create community --repo DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK --color 0E8A16 --description "Community model or config submission"
```

The `community` release must stay a pre-release. Whales' updater reads `/releases/latest`, which skips
pre-releases, and the website's release list skips them too (it also ignores any release whose tag isn't a
version). Anything else that lists this repository's releases should skip the `community` tag as well. Until the
branch exists, Whales and the website say that nothing has been shared yet.

## Adding a submission

People send files with the issue form. For each one:

1. Download the attachment or link, unzip it, and look at it. Only list files you trust: a model is run by ONNX
   Runtime on the user's PC, and the checksum only proves that people get the same file you checked.
2. Run the script with the details from the issue:

   ```powershell
   powershell -ExecutionPolicy Bypass -File tools\Add-CommunityEntry.ps1 -File "C:\in\Fortnite Body by Someone.onnx" `
     -Kind model -Title "Fortnite body" -Game Fortnite -Author Someone `
     -Description "Body boxes, trained on 4,000 screenshots." -ImageSize 640 -Classes enemy

   powershell -ExecutionPolicy Bypass -File tools\Add-CommunityEntry.ps1 -File "C:\in\Fortnite soft aim.cfg" `
     -Kind config -Title "Fortnite soft aim" -Game Fortnite -ModelId fortnite-body
   ```

   Add `-WhatIf` first to see what it would do. The script checks the entry the way the app does, names the file
   `<Title> by <Author>.onnx` (or `.cfg`) unless you pass `-FileName` (submitted exports are often just
   `best.onnx`), computes the size and SHA-256, uploads the file to the `community` release (checking GitHub's size
   and digest of the upload), and adds the entry to `catalog.json` on the branch. If updating the list fails, it
   deletes the uploaded file again.

   For a config, it removes the device settings and refuses the file when a setting holds the wrong kind of value
   (text where Whales expects a number, for example; it reads which is which from `Aimmy2\Class\Dictionary.cs`).
   That is all: unlike Whales' own downloads, the website file keeps unknown keys and dropdown values Whales
   doesn't offer, and people load it as it is when they drag it onto Local Configs. Look at the config before you
   publish it.
3. Close the issue with a link to the entry.

`-Check` reads the published list and reports any problems without changing anything.

To remove an entry, delete it from `catalog.json` on the `community` branch, then delete its asset
(`gh release delete-asset community <asset name> --repo DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK`). Removing the
entry first means no one is offered a file that is gone. A changed file gets a new file name and a new entry, so
nobody's download fails its checksum halfway through a change.

## Limits

- The website asks GitHub's API for the list, which allows 60 requests an hour per visitor. It keeps the list for
  30 minutes in the browser. Whales reads the raw file, which has no such limit, and keeps it for 30 minutes in
  `bin\cache\community-catalog.json`.
- Release assets can be up to 2 GB on GitHub; Whales takes models up to 512 MB and configs up to 256 KB.
- `whales://` links (opening a website entry straight in Whales) are not part of this version.
