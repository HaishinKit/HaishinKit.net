# SDK scene collection exchange

The SDK uses the manifest `{"format":"haishinkit.scene","version":"0.2.0"}`.
The root `scene.json` contains `selectedIndex` and an ordered `scenes` array.
Each entry extends a snapshot with a `resources` map and its own `rights` ledger.
Resource keys are the original flat filenames. Values are physical ZIP paths
`media/<sha256>.<extension>`. The ASCII extension is lowercased and falls back
to `bin` when outside the 1–16 ASCII alphanumeric profile. A scene's snapshot
and rights still refer to its logical `media/<filename>` paths.

The archive supports 256 scenes and 256 physical entries under `media/`. The
128 MiB logical resource budget counts each mapped resource for each scene.
`scene.json` is limited to 8 MiB, individual snapshots and ledgers to 4 MiB
each, and ZIP size to 136 MiB including the conservative STORE entry budget.
`CREDITS.txt` is an optional generated view of the individual ledgers.

Generate the .NET collection exchange fixture with:

```powershell
dotnet run --project validation/scene/SceneValidation.csproj -c Release -- --collection-fixture validation/scene/rights-fixtures
```

Compare root JSON as values, permitting null or absent optional rights
fields, and check all `media/` contents byte for byte, including JSON media.
Compare credits by their ledger-derived content.
