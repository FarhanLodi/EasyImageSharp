# Support

EasyImageSharp is an MIT-licensed project maintained in people's spare time. This page says where to ask
for help, which releases receive fixes and for how long, how the supported .NET versions are chosen,
and how an API is retired. Security reports follow [SECURITY.md](SECURITY.md), not this page.

> **Status: draft.** The support windows below have not been confirmed by the maintainer yet. Until they
> are, treat them as the intended policy rather than a commitment.

---

## Getting help

| You have | Go to |
|---|---|
| A question about how to do something | [GitHub Discussions](https://github.com/FarhanLodi/EasyImageSharp/discussions) |
| A bug: a crash, wrong pixels, an exception outside the documented contract | [Bug report](https://github.com/FarhanLodi/EasyImageSharp/issues/new/choose) |
| A file the library should decode but does not | The *format support* issue template |
| A feature proposal | The *feature request* issue template |
| A security problem | [Private vulnerability reporting](https://github.com/FarhanLodi/EasyImageSharp/security/advisories/new). Never a public issue. |

A useful report names the package and version, the target framework, the operating system and CPU
architecture, and includes the input file or the script that generates it. For an image that decodes
wrongly, the file itself is usually the whole report.

There is no paid support and no response-time guarantee outside the security targets in
[SECURITY.md](SECURITY.md#what-to-expect).

---

## Versioning

All packages follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html) and are released together
with the same version number: `EasyImageSharp`, `EasyImageSharp.AI`, `EasyImageSharp.SkiaSharp` and
`EasyImageSharp.LittleCms`. Use the same version of every EasyImageSharp package in one application.

- **Patch** releases (`1.2.x`) contain bug and security fixes only. No API is added or removed.
- **Minor** releases (`1.x.0`) add API and may change behaviour that was documented as a defect.
  Intentional output changes are called out in [CHANGELOG.md](CHANGELOG.md).
- **Major** releases (`x.0.0`) are the only releases that remove or change public API.

Every pack of `EasyImageSharp` and `EasyImageSharp.AI` is compared against a published baseline release
with .NET package validation, so a binary-breaking change cannot ship in a minor or patch release by
accident. The two newer add-ons join that check once they have a second published version.

---

## Supported releases

Only the newest minor release line is actively developed. When a new minor release ships, the previous
line receives **security fixes for six months** from that date. Bug fixes that are not security
fixes go into the newest line only; upgrading within a major version is meant to be safe.

| Release line | Status | Fixes | Security fixes until |
|---|---|---|---|
| 1.4.x | Current | Bugs and security | Six months after 1.5.0 ships |
| 1.3.x | Security only | Security | 2027-06-22 (six months after 1.4.0, released 2026-12-22) |
| 1.2.x | Security only | Security | 2027-05-15 (six months after 1.3.1, released 2026-11-15) |
| 1.1.x | Security only | Security | 2027-04-14 (six months after 1.2.0, released 2026-10-14) |
| 1.0.x | Security only | Security | 2027-03-03 (six months after 1.1.0, released 2026-09-03) |
| 0.x previews | Unsupported | None | Ended |

When a new **major** version ships, the last minor line of the previous major receives security fixes
for **twelve months**, so applications have a full year to move across a breaking release.

A security fix for an older line is released as a new patch of that line. Fixes are not backported to
lines whose window has ended.

---

## .NET versions

The packages target `net10.0` and `net11.0`. Microsoft supports both until 2028-11-14.

- `net11.0` is added in 1.4.0; 1.3.1 targets `net10.0` only.
- New .NET releases are added as a target in a minor release after their general availability.
- A target framework is dropped once Microsoft's support for it has ended. `net8.0`, whose support ended on
  2026-11-10, was dropped in 1.3.1; 1.2.x is the last release line that includes it.
- The removal of a target framework is announced in [CHANGELOG.md](CHANGELOG.md).

The support dates come from Microsoft's
[.NET release policy](https://dotnet.microsoft.com/platform/support/policy/dotnet-core).

---

## Third-party dependencies of the add-on packages

The core package has no package dependencies. The add-ons depend on ONNX Runtime, SkiaSharp and
HarfBuzz, and Little CMS. Their versions are raised in minor releases, or in a patch release when an
upstream security fix affects how EasyImageSharp uses them. Models fetched by `EasyImageSharp.AI` are
pinned by SHA-256 checksum, and changing a pinned model is treated as a behaviour change and listed in
the changelog.

---

## Deprecation

1. A public API that is going away is first marked `[Obsolete]`, with a message that names its
   replacement, in a minor release. It keeps working.
2. It is removed no earlier than the next major release, and the removal is listed in
   [CHANGELOG.md](CHANGELOG.md) under that release.
3. A whole package that is discontinued is marked deprecated on NuGet with the recommended alternative,
   and its last release line keeps the security window described above.

Behaviour that was documented as a defect can be corrected in a minor release; the changelog says so
explicitly when the correction changes existing output.
