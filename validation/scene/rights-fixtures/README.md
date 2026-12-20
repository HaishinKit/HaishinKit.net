# Scene 0.2.0 exchange fixtures

- `clock.png` is a generated RGB test pixel.
- `dotnet-custom-timers.scene` is written by the public .NET capture and archive APIs. The validation project creates two example.timer provider instances sharing one material and one declaration. The example does not add a timer renderer to the SDK.
- `wire-reference.scene` reuses the test snapshot and media with a handwritten 0.2.0 rights ledger. This reference does not come from a Swift or Kotlin runtime.

From the SDK root, regenerate with:

```powershell
dotnet run --project validation/scene/SceneValidation.csproj -c Release -- --rights-fixtures validation/scene/rights-fixtures
```

Compare manifest.json and scene.json as decoded JSON values. For the legacy wire-reference.scene, compare the root rights.json too. Treat optional rights nulls and omissions equivalently. Compare each media entry byte for byte, including media with a JSON extension. Ignore ZIP compression, entry order, and JSON formatting.
