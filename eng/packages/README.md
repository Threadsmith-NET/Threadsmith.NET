# Patched TUIKit package

`TUIKit.1.13.1-threadsmith.1.nupkg` is a temporary Threadsmith build from local
commit `5917ecbd21f16422c7deb1cb82a80b877f348c7a`. Its source tree is identical to
[published fork commit 36c0eb74882f4295c5c8020febb38d69e4a076ce](https://github.com/mmike87/TUIKit/tree/36c0eb74882f4295c5c8020febb38d69e4a076ce):
both Git tree IDs are `dd294d3ce068ab0347ee8e29e9ff5fe822f848be`.
It includes the console-input shutdown fixes awaiting upstream review in
[TUIKit PR #2](https://github.com/jchristn/TUIKit/pull/2).
This is not an upstream release. NuGet source mapping selects this archive for
TUIKit in local builds and CI. It contains only the platform-independent net10.0
assembly used by Threadsmith's net11.0 application, with no managed dependencies.

Archive SHA-256: `32a372be5614bfd861c2771701d9fc2dc0501a320ab22d3d5f31d32f7534a524`.
Assembly SHA-256: `aa585703d6a3e27de48fc3e6024a19f4f93380934eebd9ddb5f1d0237b29f431`.
The release evidence register also records the archive SHA-512 and verifies it
before publication. Do not overwrite this package version when changing code;
create a new version and update its evidence.

Built with .NET SDK 11.0.100 from the clean fork checkout:

```powershell
dotnet pack C:/path/to/TUIKit/src/TUIKit/TUIKit.csproj -c Release `
    -p:TargetFrameworks=net10.0 -p:PackageVersion=1.13.1-threadsmith.1 `
    -p:RepositoryUrl=https://github.com/mmike87/TUIKit `
    -p:RepositoryCommit=5917ecbd21f16422c7deb1cb82a80b877f348c7a `
    -p:RepositoryBranch=bug/assorted-bugs-and-perf-fixes `
    -p:IncludeSymbols=false -p:GeneratePackageOnBuild=false `
    -o C:/path/to/Threadsmith/eng/packages
```

The MIT copyright/license, font attribution, and font removal notice have exactly
the same SHA-256 values as the existing
[TUIKit notice inventory](../release/legal/TUIKit-1.11.2/candidate-evidence.json).
All 133 embedded `.flf` resources were extracted from the compiled assembly and
their SHA-256 values matched that inventory. The existing full
[MIT license](../release/legal/TUIKit-1.11.2/TUIKit-LICENSE.txt), font headers,
attributions, and WTFPL text therefore remain the shipped legal evidence. This
does not relabel the fonts as MIT. The release notice and SBOM generators record
the patched package version and fork commit.

The user verified both Ctrl+C and `/quit` return successfully with this fork on
Windows. This does not establish equivalent native terminal behavior on other
platforms.
