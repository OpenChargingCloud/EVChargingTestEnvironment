# AGENTS.md — EVChargingTestEnvironment

Guidelines for AI coding agents working in this repository.

## 1. What this is

The wiring of a whole charging site in one process: a vehicle, a charging station, a local
controller, a CSMS, an EMSP and a grid operator, pointed at each other and holding the
certificates they need. Each of them is a repository of its own under `libs/`; this one adds no
component, only the wiring and the tests that need two components at once. .NET 11, NUnit 5.

| Where | What |
|---|---|
| `EVChargingTestEnvironment/` | The program: `Program.cs` (command line), `ChargingTestEnvironment*.cs` (built, wired, started), `PKI/`, `SharedAccounts.cs` (`--shared`), `ConsoleMux.cs` |
| `EVChargingTestEnvironmentTests/` | The tests no single component can hold: OCPI peering, OCPP over SSH, commissioning, Authorize, hop-by-hop, CSMS migration |
| `libs/` | 33 git submodules: the components (`EV`, `ChargingStation`, `LocalController`, `CSMS`, `EMSP`, `GridOperator`, `Gateway`, `RoamingHub`, the servers, …) and the libraries they are built on (`Hermod`, `Styx`, `MetrologicalCBOR.NET`, `COSE.NET`, `DCC.NET`, `TOTP.NET`, `WWCP_Node`, `WWCP_Core`, `WWCP_OCPP`, `WWCP_OCPI`, `WWCP_ISO15118`, …) |
| `Directory.Build.props` | One `MetrologicalCBOR.NET` for the whole build, `libs/MetrologicalCBOR.NET`: `COSE.NET` brings a nested copy of its own, which must not be built beside it |
| `Entwurf-*.md` | Design drafts of transports between components, in German, each with its "Stand" |
| `tools/` | `build-webassets.sh` (the CSS some OCPP projects embed) |
| `run.sh`, `updateAndBuild.sh` | Start the site; pull everything and build |

`README.md` explains the site, its ports, the PKI and the switches. Most features are developed in
the submodules, each with its own tests; this repository pins them.

## 2. Rules that are not negotiable

1. **Never commit or publish the ISO 15118 schemas** that `libs/WWCP_ISO15118/tools/download-schemas.sh`
   fetches. They are ISO's, licensed for use, not for redistribution. Cite ISO 15118 by clause, never
   copy its text.
2. **Commit and push only when asked to.** Never a force push, never `--no-verify`, never
   `--no-gpg-sign`.
3. **Never install a root certificate or change system settings.** Every CA here lives in a
   component's own certificate store; nothing goes into the machine's store.
4. **Changes you did not make may be the maintainer's own.** Other sessions and people work in this
   same checkout and its submodules at the same time. Say that the origin of a change is unknown and
   ask; do not revert it, and commit only your own files (`git commit -- <paths>`).
5. **Never revert with `git checkout` or `git reset`, never `git stash`.** Never kill processes by
   image name: the `testhost` processes running may be someone else's tests.
6. **No backward compatibility.** When a name, a file format or an API changes, old files and old
   callers are not supported.
7. **Do not hide a red test.** A test that fails only now and then is re-run alone; one that fails
   alone is a finding to report.

## 3. Build and test

```bash
git submodule update --init --recursive
bash libs/WWCP_ISO15118/tools/download-schemas.sh
bash tools/build-webassets.sh          # needs sass
dotnet build EVChargingTestEnvironment.slnx
dotnet test  EVChargingTestEnvironmentTests
```

- The build runs `npm` in each component's `Frontend/`; `-p:SkipFrontendBuild=true` leaves that out.
- On Windows, `git config --global core.longpaths true`.
- `dotnet test EVChargingTestEnvironmentTests` takes about 15 minutes; the components' suites
  (`libs/<Component>/<Component>Tests`) take between 3 and 20 minutes each. Run them in the
  background.
- **Locked DLLs** (`MSB3021`/`MSB3027`, "being used by another process") mean someone else's
  tests run from the same `bin/`. Wait, or build elsewhere: `dotnet test <project> -o <scratch dir>`.
  Tests that look for the sources above their output directory (`SourceRules…`,
  `NoTextOf…PutsAnArticleBeforeAName`, `ThePages…`) fail outside the repository; run those from
  the normal `bin/`.
- Tests that talk over real sockets can fail under load. Re-run a failed test alone
  (`--filter "Name~<test>"`) before calling it a failure.

## 4. Language and naming

- Code, comments, messages and commits in **English**. The `Entwurf-*.md` drafts and the
  conversation with the maintainer are in German.
- A component **connects to** another, it never "dials" it: in prose and in names
  (`OCPPConnecting`, `ConnectTo…`, `OutboundConnections`).
- A TCP/IP port is an `IPPort` wherever it is declared: fields, parameters, records, test helpers.
  `ToUInt16()`/`ToInt32()` only at a socket, a wire encoding or a JSON number.
- The login of a station, back end or node is `User_Id Login`, never `Id`, `UserId` or a `String`;
  its JSON key is `"login"`. Groups keep their `String` ids.
- C# in the house style of the neighbouring files: explicit CLR names (`String`, `Int32`,
  `Boolean`), `#region`s, aligned columns. Comments explain *why*.
- New files start with the licence header of their neighbours (Affero GPL 3.0).
- Keep a file's line endings and BOM. The index holds LF; most work-tree files are CRLF. Check with
  `git ls-files --eol <file>`. In Git Bash `sed -i` turns CRLF into LF: use `perl -pi` or an editor.

## 5. Updating dependencies

- NuGet: one version of a package across all repositories. `Microsoft.NET.Test.Sdk` in particular
  has to match Hermod's `HermodTests`, or projects that reference it fail with `NU1605`.
  `libs/Styx` alone uses central package management (`Directory.Packages.props`).
- npm: `npm update` within the ranges of each `package.json`; compare the lock files before and after.
  TypeScript stays at 6 (7 breaks `ts-loader` 9.6), and `@types/node` stays at 24 where it is pinned
  (`libs/WWCP_Node`). The frontends override `css-what` with `^8.1.0` against the advisories reached
  over `html-webpack-plugin`; never `npm audit fix --force`. The install script of `@parcel/watcher`
  stays unapproved.
- After an update: each frontend's `npm run typecheck`, `npm run build`, `npm test` and `npm audit`,
  then the .NET suites of the touched components and this repository's tests.

## 6. Commits and remotes

Submodules first, then this repository with their new pointers. Every repository, this one and each
submodule, has three remotes, and every push goes to all three:

| Remote | Where |
|---|---|
| `origin` | GitHub |
| `git1` | `ssh://git@git1.graphdefined.com:5001/<Org>/<Repo>.git` |
| `git2` | `ssh://git@git2.graphdefined.com:5002/<Org>/<Repo>.git` |

- Fetch before every commit and push: other sessions push to the same repositories, often the same
  kind of change. Fast-forward over them; where a file of yours equals theirs, `git add` it and
  `git merge --ff-only`. Stop when a remote refuses.
- Commit messages say what changed and why, in sentences; the test counts that were green go in the
  body. A commit of this repository that moves the submodules begins with
  "Every submodule at its master:" and names what came with them.
- Check the staged files for `bin`, `obj`, `TestResults`, `node_modules`, `data/` and the ISO schemas.
