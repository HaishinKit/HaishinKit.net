# Building and checking the modular feed

Use the .NET 10 SDK, Bash and Python 3.9 or later. Run from the SDK root.

```sh
bash scripts/pack.sh
```

The default output is `obj/nuget/releases/<version>`. The version comes from
[Directory.Build.props](../Directory.Build.props). To test a different version,
choose a new output directory and pass the version as the second argument.

```sh
bash scripts/pack.sh ./obj/nuget/trial 0.1.0-local.2
```

## What the command does

1. Build the release assemblies in a temporary directory. The modular pack
   scripts enable Vulkan on both target frameworks to match desktop builds.
   The source build's portable Vulkan option stays opt-in.
2. Pack the base SDK once, six codec providers, three transports, three screen
   object packages and two registration packages. Check both frameworks, managed assemblies,
   dependency versions, notices, icon, package README, IntelliSense XML and the
   archive file list. Reject private staging inputs and extra files.
3. Restore isolated consumers for the base, every provider and each aggregate.
   SDK packages must come from the new feed. Third-party dependencies come from
   the build's NuGet cache. The screen object check publishes for three desktop
   operating systems and runs the rendering checks on the current host.
4. Move the verified feed into place only when all checks pass. The requested
   directory must not already exist. This command does not upload packages,
   create tags, sign files or access publishing credentials.

The output contains 15 `.nupkg` files and `release.json`. The manifest records the SDK revision when available and lists
filenames and SHA-256 checksums in dependency order. Start with `HaishinKit`,
then the individual providers, then `HaishinKit.Streaming`, `HaishinKit.Codecs`
and `HaishinKit.ScreenObjects.All`. Keep the manifest with the original local artifacts.
Use a fresh version for each published set.

## Choose screen objects

The local feed includes three screen object packages. The published
`0.1.0-preview.2` release predates this layout.

| Package | Use |
| --- | --- |
| [HaishinKit.ScreenObjects.Pag](packages/HaishinKit.ScreenObjects.Pag.md) | `PagScreenObject` and `PagDecoder` for mixer layers and previews. Supply libpag separately. The only package dependency is the base SDK. |
| [HaishinKit.ScreenObjects.Lottie](packages/HaishinKit.ScreenObjects.Lottie.md) | `LottieScreenObject.Open` for playback via Skottie without browser packages. |
| [HaishinKit.ScreenObjects.All](../Mixer/Screens/All/PACKAGE.md) | Both animation packages, text, images, browser capture and the Windows lottie-web player. |

To use both animation formats without the browser dependencies, reference the two
standalone packages together.

### Upgrade an existing app

1. Replace the retired `HaishinKit.VisualSources` package reference with
   `HaishinKit.ScreenObjects.All`. For a source build, point the project reference
   to [HaishinKit.ScreenObjects.All.csproj](../Mixer/Screens/All/HaishinKit.ScreenObjects.All.csproj).
2. If your app used animation types from the base SDK alone, add the matching
   standalone packages instead. The full package already includes both.
3. Use the same version for all HaishinKit packages, restore and rebuild the app.
   The types keep their names and namespaces but now live in separate assemblies.

## Check the application

In a Studio checkout that supports the 15-package feed, run the following with the absolute feed path.
Studio reads the manifest and verifies the local archives before restoring.
Append `--native` to exercise software codecs and capture settings on a host
with the required libraries. Other hosts still need their own runtime tests.

```sh
bash desktop/Validation/nuget/run.sh /absolute/path/to/feed
```

## Individual development feeds

The original scripts still accept a feed directory and optional version.
Use a separate directory for development builds and keep the version consistent.
`scripts/pack-screen-objects.sh` builds the base SDK and all three screen object
packages. The older `scripts/pack-visual-sources.sh` forwards to this script
and produces the same packages.

```sh
feed=./obj/nuget/development
bash scripts/pack-codecs.sh "$feed"
bash scripts/pack-streaming.sh "$feed"
bash scripts/pack-screen-objects.sh "$feed"
python3 validation/nuget/check.py "$feed"
bash validation/codec-packages/run.sh "$feed"
bash validation/streaming-packages/run.sh "$feed"
bash validation/visual-sources-packages/run.sh "$feed"
```

See [native setup](nuget-native.md) and the [redistribution inventory](nuget-licenses.md).
Only the separate [codec](codec-packages.md) and [transport](streaming-packages.md)
pack scripts accept private staging via `HK_CODEC_ASSETS` and `HK_STREAMING_ASSETS`.
If native binaries are staged for a provider, packing requires at least one notice
in that provider's `licenses/` directory. Check the contents and permissions
for each build separately.
