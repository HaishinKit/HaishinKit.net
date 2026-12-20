# Publishing HaishinKit.net

[Publish NuGet packages](../.github/workflows/publish.yml) runs only on a
published GitHub Release in the public `HaishinKit/HaishinKit.net` repository.
This includes published pre-releases. A branch push, tag push, draft or edit
does not publish packages. Publishing a Release is the approval step.

## One-time setup

1. Create a GitHub environment named `nuget` and allow only tags matching `v*`.
   Set its `NUGET_USER` secret to the **individual NuGet.org username** of
   the organization member who creates the policy.
2. In [NuGet.org Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing),
   choose package owner **HaishinKit**, GitHub owner **HaishinKit**,
   repository **HaishinKit.net**, workflow file **publish.yml** and
   environment **nuget**. Allow new packages and new versions for
   `HaishinKit` and `HaishinKit.*`. No persistent API key is required.
3. Keep GitHub Releases mutable to allow attaching artifacts after publication.
   Restrict release and tag creation to trusted maintainers.

## Release a version

1. Update `HaishinKitPackageVersion` in [Directory.Build.props](../Directory.Build.props).
   Run [the local package checks](nuget-packages.md) and review
   [native dependencies](nuget-native.md) and [notices](nuget-licenses.md).
2. On GitHub, choose a commit on `main` and create a release with the tag
   `v` followed by the exact package version. For example, mark
   `v0.1.0-preview.1` as a pre-release and leave that option off for `v0.1.0`.
3. Publish the release. The workflow packs and tests all 13 packages, verifies
   the manifest and tag, then obtains a short-lived NuGet key. It pushes in
   dependency order and attaches the original archives and `release.json`
   to the GitHub Release. Check that the Actions run succeeds and the
   packages become available on NuGet.org.

## Recovery

Use **Re-run failed jobs** to reuse the verified artifact within 14 days.
If some packages were accepted, wait for NuGet indexing before retrying.
The publisher skips matching archive contents, allowing for NuGet's added
signature. A conflicting version stops the job. Do not move a published
tag or replace a package. Correct the source and release a new version.
If only attachment failed, check existing release assets against the manifest
and upload missing files from the run artifact. The manifest contains hashes
of the original archives. NuGet.org adds a signature to its downloads.
