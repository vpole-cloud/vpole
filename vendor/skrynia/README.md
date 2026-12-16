# Skrynia package for Pole

This directory is the NuGet source for the exact package IDs `Skrynia` and `PCRE.NET`.
It distributes the Pole-qualified build `1.0.0-dev.driver313.20261115.16` of
[lsbV/Skrynia](https://github.com/lsbV/Skrynia) under the [Apache 2.0 license](LICENSE).
The package contains the adapter for MongoDB.Driver 3.13.0. Both Pole.Server profiles use the
same build. Embedded selects the adapter at runtime.

Package SHA-256 is `561c74a72a8ba3e28c96f013ba196f76fddefb37b6c3ebd3745d2eef3cb0d7dd`.
To verify a fresh restore and the server restart, see the [Embedded profile](../../docs/embedded-profile.md).

The transitive dependency `PCRE.NET` 1.6.1 is staged here as its unmodified upstream NuGet archive,
including its native PCRE2 libraries. Its SHA-256 is
`6f2e81cf0ff7e477f5335be4ca31bff89754cce96512d8841e4d6c3813e288b2`.
It is distributed by [ltrzesniewski/pcre-net](https://github.com/ltrzesniewski/pcre-net) under
BSD-3-Clause; the bundled PCRE2 library has its own license included in [PCRE.NET-LICENSE](PCRE.NET-LICENSE).
See [PCRE.NET-LICENSE](PCRE.NET-LICENSE) and the immutable archive/source identities in
[provenance.json](provenance.json). All remaining public dependencies restore from nuget.org.

Skrynia .16 was packed from the qualified working-tree source archive identified in provenance,
on the recorded upstream base commit. The source archives are qualification artifacts; the NuGet
archive is the checked-in distribution used by Pole. The reviewed archive differs from the packed
archive only in `docs/driver-compatibility.md`. Rebuilding or substituting another archive at this
version is not supported; qualification of a different binary requires a new version and digest.
