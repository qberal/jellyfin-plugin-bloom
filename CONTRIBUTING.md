# Contributing to Bloom

Thanks for helping! Bug reports, ideas and pull requests are all welcome.

## Issues

Open an issue with one of the forms: [bug](https://github.com/qberal/jellyfin-plugin-bloom/issues/new?template=bug_report.yml),
[idea](https://github.com/qberal/jellyfin-plugin-bloom/issues/new?template=feature_request.yml) or
[question](https://github.com/qberal/jellyfin-plugin-bloom/issues/new?template=question.yml). English or French,
whichever you prefer. For a security issue, see [SECURITY.md](SECURITY.md).

## Pull requests

For anything bigger than a small fix, open an issue first so we can agree on the approach.

1. Branch from `main`, one change per pull request.
2. Build and test (you need the .NET 10 SDK, and Docker for the end-to-end test):

   ```bash
   dotnet test Bloom.slnx     # unit tests, also run by CI on every pull request
   ./dev/e2e.sh               # two real Jellyfin servers become friends and sync
   ```

   [How it works → Development](docs/how-it-works.md#development) lists the other modes and the code layout.
3. Text people see goes in English and French: the settings page has both, and so do `README.md`, `docs/guide.md`
   and `docs/how-it-works.md` (with their `.fr.md` versions).
4. Say in the pull request how you tested it.

Pull requests are squash-merged into `main`. `CHANGELOG.md` is written when a release is made, so you don't need to
edit it.

By contributing, you agree that your work is released under the [GNU GPL v3](LICENSE), like the rest of Bloom.
