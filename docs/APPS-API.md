# The API for apps

`/api/apps/v1` is the fixed interface for programs on other devices (first: MatDrive for iPhone and iPad). MatFile's own pages use `/api/fs`, `/api/jobs` and
`/api/search`; those change with the pages, this one does not: **a word or a field is only ever added**. Its shapes are those of MatDrive's API for apps, so an app speaks to
both with nearly the same code.

- JSON in camelCase, UTF-8; a value that is not there is left out; enums by their name (`"Folder"`); times in UTC (`2026-12-24T20:15:00Z`).
- An error is `{"message", "field"?, "current"?}`: a sentence in the language of the request (`Accept-Language`, English or German), the field it belongs to, and with a taken
  name the item that has it.
- `429` and `503` are **not refusals**, even though they carry a sentence: what was asked for is still wanted. An app keeps it and tries again later; an upload stays in its
  queue, and one location that does not answer does not hold up the uploads to others.
- Every call checks the path and the rights of the person at that storage location again, as the pages do.

| Status | Meaning |
|---|---|
| `400` | a value that does not work (`field` says which) |
| `401` | the key is no longer good: sign in again. Never for anything else |
| `403` | the person lacks the right |
| `404` | no such item, upload, job or call |
| `409` `field: "name"` | the name is taken, `current` is the item that has it |
| `413` | larger than this server takes |
| `416` | a range outside the file |
| `423` | somebody else has the file open or locked |
| `429` | too many requests, try again later (`Retry-After`) |
| `503` | the storage location does not answer right now, try again later |
| `507` | no space left |

## Signing in a device

The program never sees a password: it shows a code, the person allows the device in the browser (`/Account/Devices`). The calls are those of MatPlatform
([MatDesign, docs/PLATFORM.md, "Devices"](https://github.com/Real-TTX/MatDesign/blob/main/docs/PLATFORM.md)):

| Call | Answer |
|---|---|
| `POST /api/apps/v1/device/start` `{client, deviceName}` | `{deviceCode, userCode, verificationUrl, interval, expiresIn}` |
| `POST /api/apps/v1/device/poll` `{deviceCode}` | `202 {code: "authorization_pending"}`, once `200 {token, accountName, email?}`, `403 {code: "access_denied", message}`, `410 {code: "expired_token", message}` |
| `POST /api/apps/v1/device/logout` | `204`, the key is worth nothing afterwards |

Every other call sends the key: `Authorization: Bearer mdk_…`. It works only below `/api/apps`. A device acts with the rights its person has at that moment. It ends when the
person disconnects it, when the account is switched off or deleted, and when a new password is set. With MatIdentity it also ends when an administrator there switches the
person off, signs them out or changes their role or access; signing out of one browser, "sign everyone out" and a new password the person sets there leave it connected.

## Files: `/api/apps/v1/files`

### `GET /capabilities`

`{product: "MatFile", version, can: ["download","upload","createFolder","rename","delete","search","sort"], maxFileBytes?, maxSimpleUploadBytes, chunkBytes}`. What the server can at
all; `maxFileBytes` is missing when there is no limit. An app shows a button only for a word it finds, and skips words it does not know. There is no trash: `delete` is for good.

### Items

```json
{"id": "Mzpmb3Rvcy9ESjEuanBn", "parentId": "Mzpmb3Rvcw", "kind": "File", "name": "DJ1.jpg", "size": 48211, "contentType": "image/jpeg",
 "eTag": "\"bc53-8de1…\"", "modifiedAt": "2026-12-24T20:15:00Z", "location": "/Photos/fotos"}
```

- `id` is opaque: hand it back as it came. It names a place, not a file: after a rename the item has another one, and so has **everything below a renamed folder**. An app replaces
  the row by the old id, forgets the lists it kept below, and gives uploads that still wait for such a folder the new id. An id that leads nowhere is a `404`.
- `eTag` (files only, with its quotes) is made of size and time of the last change; there is no checksum, except in one answer ("Uploading").
- `size`, `contentType` and `eTag` belong to files. `modifiedAt` is missing where nobody was asked for it: at a storage location and at the `folder` of a list.
- `location` is the path of the folder the item lies in, beginning with the name of the storage location; `/` for a storage location itself.
- `can` stands in a list, in the answer of a single item and at every hit of a search: what the person may do **there** – some of `download`, `upload`, `createFolder`,
  `rename`, `delete`. The items of a list do not repeat it. At a file `upload` and `createFolder` mean the folder it lies in.

| Call | Notes |
|---|---|
| `GET /items?parentId=&sort=&descending=&offset=&limit=` | `{folder?, items, total, offset, limit, can}`. `sort`: `Name` (default), `Modified`, `Size`, `Type`; folders always come first. `limit` 1–500, default 200 (what lies outside becomes the nearest). Without `parentId`: the storage locations the person may see, in their own order, as folders, with an empty `can`. Hidden files are left out, and so are the few whose name no id can lead to (a backslash, control characters). The first page is always read anew, the following ones belong to it for 30 seconds |
| `GET /items/{id}` | the item, with `can` |
| `GET /items/{id}/content` | the bytes; `ETag`, `Last-Modified`, `If-None-Match` (`304`), ranges with `If-Range`; `HEAD` answers the same without the bytes |
| `POST /folders` `{parentId, name}` | `201` the folder |
| `POST /items/{id}/rename` `{name}` | the item with its new id |
| `DELETE /items/{id}` | for good. `204` when it is done; a folder that takes longer: `202 {id, status, percent}`, then `GET /jobs/{id}` |
| `GET /jobs/{id}` | `{id, status, percent, message?}`, `status`: `Pending`, `Running`, `Completed`, `Failed`, `Cancelled` |
| `GET /search?q=&parentId=&offset=&limit=` | `{items, total, offset, limit, isPartial}`: names that contain `q`, below a folder or in every location the person may see, each with its own `can` (servers up to 1.0.27 leave it out). `isPartial`: the search stopped early (time or number), a newer one took its place, or a location did not answer: there may be more. Below two characters the page is empty |

A storage location itself cannot be renamed or deleted here (`403`); neither can the shares of an SMB server that is connected as a whole, and nothing can be created beside them.

### Uploading

A file never replaces another one. `onConflict`: `Fail` (default, `409`) or `Rename` (a free name: `Offer (2).pdf`).

- **At once**, up to `maxSimpleUploadBytes`: `POST /files?parentId=&name=&onConflict=` with the bytes as the body → `201` the item. If the answer gets lost, send it again with
  `Fail`: when the file that has the name is just as large, `current` in the `409` carries its `sha256` (lowercase hex; only with the right to download). The same checksum: it is
  this file, and it has arrived.
- **In pieces** (`chunkBytes` each, at most twice that):
  1. `POST /uploads` `{size, parentId, name, onConflict}` → `201 {id, size, received, chunkBytes, expiresAt}`. A taken name and a file that is too large are refused here already.
  2. `PUT /uploads/{id}/chunk?offset=` with the bytes → the same state. A piece that arrived already does no harm, of one that arrived in part the rest is taken; a gap is a `400`
     with `field: "offset"`, more bytes than announced a `400` with `field: "size"`, and nothing of that piece counts.
  3. `POST /uploads/{id}/finish` → `201` the item. Asked again after a lost answer it says the same item once more. While bytes are missing it is a `400` with `field: "offset"`.
     If the name was taken meanwhile (`409`) or the location has no space (`507`), the upload stays and `finish` can be asked again.
  - `GET /uploads/{id}` after a break: `received` says where to go on. `DELETE /uploads/{id}` gives it up. An upload is kept for 24 hours after its last piece
    (`expiresAt`).

A file appears in its folder only when it is complete.
