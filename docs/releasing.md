# Publishing HaishinKit.net

[Publish NuGet packages](../.github/workflows/publish.yml) runs only on a
published GitHub Release in the public `HaishinKit/HaishinKit.net` repository.
This includes published pre-releases. A branch push, tag push, draft or edit
does not publish packages. Publishing a Release is the approval step.

## One-time setup

1. Create a GitHub environment named `nuget` and allow only tags matching `[0-9]*.[0-9]*.[0-9]*`.
   Set its `NUGET_USER` secret to the **individual NuGet.org username** of
   the organization member who creates the policy.
2. In [NuGet.org Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing),
   choose package owner **HaishinKit**, GitHub owner **HaishinKit**,
   repository **HaishinKit.net**, workflow file **publish.yml** and
   environment **nuget**. Allow new packages and new versions for
   `HaishinKit` and `HaishinKit.*`. No persistent API key is required.
3. Restrict release and tag creation to trusted maintainers.

## Release a version

1. Update `HaishinKitPackageVersion` in [Directory.Build.props](../Directory.Build.props).
   Run [the local package checks](nuget-packages.md) and review
   [native dependencies](nuget-native.md) and [notices](nuget-licenses.md).
2. On GitHub, choose a commit on `main` and use the exact package version
   as the tag, without a `v` prefix. Mark `0.1.0-preview.2` as a pre-release
   and leave that option off for `0.1.0`. The initial `v0.1.0-preview.1`
   tag remains unchanged.
3. Publish the release. The workflow packs and tests all 15 packages, verifies
   the manifest and tag, then obtains a short-lived NuGet key. It pushes in
   dependency order. Check that the Actions run succeeds and the packages
   become available on NuGet.org.
4. Download the original archives and `release.json` from the Actions run
   artifact within 14 days. For immutable releases, GitHub locks assets at
   publication and the workflow skips the attachment job. For mutable
   releases, the workflow also attaches the files to the GitHub Release.

## Recovery

Use **Re-run failed jobs** to reuse the verified artifact within 14 days.
If some packages were accepted, wait for NuGet indexing before retrying.
The publisher skips matching archive contents, allowing for NuGet's added
signature. A conflicting version stops the job. Do not move a published
tag or replace a package. Correct the source and release a new version.
If only attachment failed, check existing release assets against the manifest
and upload missing files from the run artifact. The manifest contains hashes
of the original archives. NuGet.org adds a signature to its downloads.

## Publish the API reference

[Publish .NET documentation](../.github/workflows/documentation.yml) runs on tag
creation. Create one tag at a time, using the exact SDK version on `main`.
For example, `0.1.0` builds the tagged sources with DocFX and publishes to
[net/0.1.0/](https://docs.haishinkit.com/net/0.1.0/). The newest stable version
also updates [net/latest/](https://docs.haishinkit.com/net/latest/).
Previews keep their own URLs. NuGet publishing still requires a published Release.

Before the first tag, add a dedicated write-enabled deploy key to
`HaishinKit/docs.haishinkit.com` and store its private key as the Actions
secret `SSH_PRIVATE_KEY` in `HaishinKit/HaishinKit.net`. Restrict tag creation
and workflow changes to trusted maintainers. Only the publication job uses
the key. It updates the `net/` subtree on the documentation repository's `main`.

To retry after a failed build or a concurrent documentation push, run
**Publish .NET documentation** manually from `main` with the existing tag.
The workflow checks that the tag points into the history of `main` and matches
`HaishinKitPackageVersion`. It never moves the tag or publishes packages.
For local checks, [generate the reference](sdk-guide.md#generate-the-api-reference-locally)
and run `ruby validation/docs/publish_test.rb`.
