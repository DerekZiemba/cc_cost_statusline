# Releasing

Back to the [README](../README.md).
Versions, tags, and the changelog are automated by [release-plz](https://release-plz.dev) ([`release-plz.toml`](../release-plz.toml), [`release-plz.yml`](../.github/workflows/release-plz.yml)).
Binaries and the GitHub release are built by [dist](https://github.com/axodotdev/cargo-dist) ([`dist-workspace.toml`](../dist-workspace.toml), [`release.yml`](../.github/workflows/release.yml)).

`main` only accepts PR merges: there are no direct pushes.
`gh pr create` and `gh pr merge` work from the terminal.

## Flow

1. Merge PRs to `main` using [Conventional Commits](https://www.conventionalcommits.org) titles (`fix:`, `feat:`, `feat!:`).
2. release-plz opens or updates a release PR that bumps `version` in `Cargo.toml` and `Cargo.lock` and updates `CHANGELOG.md`.
3. Review and merge the release PR (edit the version or changelog in it first if needed).
4. release-plz publishes `dzmba-cc_cost_statusline` to crates.io, then tags the merge commit `vX.Y.Z` and pushes the tag.
5. The tag triggers the dist release workflow, which builds every target and publishes the archives and installers as a GitHub release.

The bump follows semver: `fix:` is a patch, `feat:` is a minor, and a breaking change (`!` or a `BREAKING CHANGE:` footer) is a major.
release-plz compares against the version on crates.io to decide what's unreleased.
release-plz does not create the GitHub release itself, dist does.

## One-time setup

- Create a fine-grained personal access token for the repository with `Contents` and `Pull requests` write access, and save it as the repository secret `RELEASE_PLZ_TOKEN`.
- A PAT is required because pushes made with the default `GITHUB_TOKEN` do not trigger the CI or release workflows.
- The release PR and tag are made with that token, so the Actions setting for `GITHUB_TOKEN` pull requests isn't needed.
- crates.io uses [Trusted Publishing](https://crates.io/docs/trusted-publishing): no registry token is stored in the repository.
  It can only be configured for a crate that already exists, so the first version is published by hand (`cargo login`, then `cargo publish`).
  Then, on the crate's crates.io settings page, add a GitHub trusted publisher for this repository with workflow `release-plz.yml`.

## Manual release

If automation is unavailable, bump `version` in a PR, merge it, then tag the merge commit and push the tag:
```sh
git checkout main && git pull
git tag vX.Y.Z
git push origin vX.Y.Z
```

The tag must equal the `Cargo.toml` version.
After changing `dist-workspace.toml`, run `dist generate` first ([building](building.md#dist-cargo-dist)).
