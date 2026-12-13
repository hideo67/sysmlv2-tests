# test suite for sysml MDKs

This project provides a common test suite to be run against various SysML v2 MDK
APIs. It provides a set of matrices to define the combination of conditions to
be tested. A set of model files are prepared, and then a test suite is provided
for each of the APIs to be tested.

The following APIs will be target of the test:

- https://github.com/Systems-Modeling/SysML-v2-Pilot-Implementation
- https://github.com/Open-MBEE/OpenSysML
- https://github.com/Open-MBEE/sysml-toolkit

The test case matrices assigns a common ID to the test cases, and each test test
suite uses the common ID.

The project has the following directory structure:

- test-suite
  - data
  - test-sysml-v2-pilot-implementation-java
  - test-opensysml-go (two suites: the Symbol API, and the element properties API)
  - test-opensysml-py (two suites: the Symbol API, and the element properties API)
  - test-opensysml-rs
  - test-opensysml-ts
  - test-opensysml-java
  - test-opensysml-dotnet (two suites: the Symbol API, and the element properties API)
  - test-sysml-toolkit-rs
  - results (created by a test run, not tracked by git)
- SysMLv2-Pilot-Implementation
- OpenSysML
- sysml-toolkit

data holds the matrix definitions and the test data, and (data/census) the
property list and corpora of the derived-property census.
test-* directories contains the test suites.
siblings of the test-suite are cloned project repositories of the MDKs to be tested.

# Test result snapshot

- [Test result snapshot](test-suite/report-all-SNAPSHOT.md)
- [Derived-property census snapshot](test-suite/census-SNAPSHOT.md)
- [Census phase 2 snapshot: values compared with the Pilot](test-suite/census-values-SNAPSHOT.md)
- [Progress across snapshots](test-suite/PROGRESS-SNAPSHOT.md): failures per suite over
  time, with release tags, built from the history of the test result snapshot

To update them, run `test-suite/update-snapshots.sh --run`. It runs every
suite and census, then writes the result and census snapshots (phase 2
included) from `results/`, and the progress page from their git history
(`test-suite/progress.py`). Without `--run`,
it writes them from the results already there. Before writing, it checks that
every suite recorded every case and that all suites of one MDK ran against the
same commit. If a check fails, it writes nothing (`--force` overrides). It
never commits.

# Releases and citing

The suite is released as tags; see
[Releases](https://github.com/hideo67/sysmlv2-tests/releases). To refer to
results or cases, cite a tag and a case id, for example
`sysmlv2-tests v1.0.0, A40-040`, rather than a commit.

Case ids are stable: new cases are appended to a matrix, and existing ids are
never renumbered. Version numbers change as follows:

- **Minor** (`v1.1.0`): cases are added (a new matrix, location or variant).
- **Patch** (`v1.0.1`): an expectation, an adapter or a reader is corrected.
  This can change outcomes without any change in an MDK.
- **Major**: only if case ids were ever renumbered, which the rule above
  excludes.
- A snapshot refresh against a newer MDK commit is not a release, since it
  does not change the suite.

Each release notes the cases added and any expectation or adapter changes. That
way a moved case can be traced either to an MDK or to the suite.
[DISCUSSIONS.md](DISCUSSIONS.md) records each step in detail.

# Building and running

The MDKs are cloned next to `test-suite` and built from source. The test
suites use those local builds, never released packages. The steps below were
used on Linux (Ubuntu under WSL2).

## Prerequisites

| Tool | Version | Needed for |
|---|---|---|
| git | any recent | cloning |
| Python | 3.10 or later | the OpenSysML Python suite, the matrix generators and report scripts |
| [uv](https://docs.astral.sh/uv/) | any recent | the Python suite's virtual environment |
| Go | 1.26 or later (OpenSysML pins toolchain go1.27.3) | building OpenSysML, the OpenSysML Go suite |
| make | GNU make | building OpenSysML |
| Node.js | 22.22.2 or later, with npm | building the OpenSysML TypeScript client, the OpenSysML TypeScript suites |
| Rust (rustup, cargo) | stable; sysml-toolkit pins 1.98.1 in its `rust-toolchain.toml` | the sysml-toolkit suite, the OpenSysML Rust suite |
| JDK | **21** | the Pilot Implementation and its suite, the OpenSysML Java client and its suite (the client needs 17 or later). The Pilot does not build under JDK 25 ("Unsupported class file major version 69"). |
| Maven | 3.9 | building the Pilot Implementation, the OpenSysML Java client and their suites |
| .NET SDK | **10.0.4xx** (OpenSysML's `global.json` pins 10.0.402, `latestPatch`) | the OpenSysML .NET client and its suites. Ubuntu's own `dotnet-sdk-10.0` is a 10.0.1xx SDK, which that pin refuses; install 10.0.402 with Microsoft's `dotnet-install.sh` (below) |

If JDK 21 is not your default JDK, set `JDK21` to its home directory. The
default is `/usr/lib/jvm/java-21-openjdk-amd64`:

```sh
export JDK21=/path/to/jdk-21
```

The .NET suites call `dotnet` from `DOTNET`, by default `~/.dotnet/dotnet`, where
Microsoft's install script puts the SDK:

```sh
curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --version 10.0.402 --install-dir ~/.dotnet
export DOTNET=/path/to/dotnet   # only if it is not ~/.dotnet/dotnet
```

## 1. Clone the MDKs

From the repository root, the directory that contains `test-suite`. The
directory names matter: the suites look for the MDKs at these paths.

```sh
git clone https://github.com/Open-MBEE/OpenSysML OpenSysML
git clone https://github.com/Open-MBEE/sysml-toolkit sysml-toolkit
git clone https://github.com/Systems-Modeling/SysML-v2-Pilot-Implementation SysMLv2-Pilot-Implementation

# sysml-toolkit needs the standard library from its submodule
git -C sysml-toolkit submodule update --init --filter=blob:none spec-refs/SysML-v2-Release
```

The three MDK directories are listed in `.gitignore`.

## 2. Build the MDKs

One script per MDK builds only what the suites use:

```sh
test-suite/build-opensysml.sh        # or name parts: grpc wasm node java rust dotnet
test-suite/build-pilot.sh
test-suite/build-sysml-toolkit.sh
```

The scripts are narrower than the commands below: the Pilot script builds only
`org.omg.sysml.interactive` and the modules it needs. The OpenSysML script
skips `sysml-prod.wasm.gz`, which `build-release-wasm` also builds. For
sysml-toolkit and the OpenSysML Rust client, the scripts compile the crates into
the suites' own target directories (`cargo test --release --no-run`), and the
suite runs then reuse them. The full commands:

```sh
# OpenSysML: builds bin/sysml-grpc (used by the Python and Rust suites) and generates the
# embedded standard library snapshot (needed to compile the Go suite)
make -C OpenSysML build-grpc

# OpenSysML WebAssembly: builds bin/wasm/release/sysml-wasm.wasm and its
# wasm_exec.js (used by the opensysml-ts-wasm suite)
make -C OpenSysML build-release-wasm

# OpenSysML TypeScript client: builds client/node/dist from the checkout
(cd OpenSysML/client/node && npm ci && npm run build)

# OpenSysML Java client: builds client/java and installs it into the local Maven
# repository (the opensysml-java suite checks that it uses this build, not a release)
JAVA_HOME=$JDK21 PATH=$JDK21/bin:$PATH mvn -B -DskipTests -f OpenSysML/client/java/pom.xml install

# Pilot Implementation: builds the fat jar
# org.omg.sysml.interactive/target/org.omg.sysml.interactive-<version>-all.jar
(cd SysMLv2-Pilot-Implementation && JAVA_HOME=$JDK21 PATH=$JDK21/bin:$PATH mvn -B -DskipTests package)
```

sysml-toolkit and the OpenSysML Rust and .NET clients need no separate step: the
Rust suites compile them as path dependencies, and the .NET suite references the
client's project (`OpenSysML/client/dotnet/src/OpenMBEE.OpenSysML`), so
`dotnet run` builds it from the checkout.

The Pilot's Maven build rewrites two committed jar files, so its checkout shows
as modified afterwards. The test report lists them as build output.

## 3. Set up the Python and TypeScript suites

```sh
cd test-suite/test-opensysml-py
uv venv .venv
uv pip install --python .venv/bin/python -e . pytest
cd ../test-opensysml-ts
npm install
cd ../..
```

This installs the OpenSysML Python client from the local `OpenSysML` checkout
in editable mode, and links the TypeScript suite to the local
`OpenSysML/client/node` build. The Go, Rust, Java and .NET suites fetch their own
dependencies on first run (Go modules, crates.io, Maven Central, nuget.org).

## 4. Run the tests

```sh
cd test-suite
./run-all.sh                    # every suite
./run-all.sh opensysml-go       # one suite (or several, separated by spaces)
./run-all.sh --list             # suite names: opensysml-py opensysml-py-props opensysml-go opensysml-go-props opensysml-rs opensysml-ts opensysml-ts-wasm opensysml-java opensysml-dotnet opensysml-dotnet-props sysml-toolkit-rs sysml-toolkit-rs-checked pilot-java
```

sysml-toolkit is run twice, from the same test-sysml-toolkit-rs crate:
`sysml-toolkit-rs` uses its compatibility reader (`derived`), which answers
values whose derivation it cannot prove complete; `sysml-toolkit-rs-checked`
uses its checked reader (`property`), which refuses them. The environment
variable `SYSML_TOOLKIT_READER` (`compatibility` or `checked`) selects the
reader. Both runs set the toolkit's closure policy with the implied library
heritage.

The OpenSysML Python client is run twice, from test-opensysml-py:
`opensysml-py` (`test_matrices.py`) reads through the Symbol API, and
`opensysml-py-props` (`test_props.py`) reads every model value through
`Model.element_properties`, the GetElementProperties RPC, by specification
property name. The environment variable `OPENSYSML_PY_SUITE` names the suite
the results are written for; `run-all.sh` sets it. The OpenSysML Go suite is
split the same way: `opensysml-go` and `opensysml-go-props`
(`props_test.go`), selected by `OPENSYSML_GO_SUITE`.

A Symbol suite finds an element through the Symbol API's own lookups and
listings. It reads what a declaration writes of itself from the Symbol's
written facts, and a derived property from the properties GetSymbol derives
when the request names them (OpenSysML #2913). Those reads follow the same
route through the abstract syntax as the props suites: the Python, Go and .NET
Symbol suites call the props reader's own code, and the Java, Rust and
TypeScript suites carry a port of it (DISCUSSIONS.md, Step 76).

The OpenSysML TypeScript client is also run twice, from test-opensysml-ts:
`opensysml-ts` over the local `sysml-grpc` (`connect()`), and
`opensysml-ts-wasm` over the local `sysml-wasm.wasm` module with no service
process (`connectWasm()`). The environment variable `OPENSYSML_TS_BACKEND`
(`grpc` or `wasm`) selects the backend. The WebAssembly module serves no
`Query` and no derived read on a Symbol, so those reads are unsupported there,
and the notes on unsupported reads say so instead of naming what the query API
offers. The TypeScript client does not bind the Symbol's written facts, so the
reads the other Symbol suites take from them are unsupported in both
TypeScript suites.

The OpenSysML .NET client is run twice, from test-opensysml-dotnet, like the
Python and Go clients: `opensysml-dotnet` reads through the Symbol API
(`SymbolReads.cs`, the Java adapter's reads) and `opensysml-dotnet-props`
through `Model.ElementPropertiesAsync`, the GetElementProperties RPC
(`PropsReads.cs`, the Python props adapter's reads). The environment variable
`OPENSYSML_DOTNET_SUITE` selects the suite; `run-all.sh` sets it. The .NET
client looks a symbol up by its reported id by default; the Symbol suite asks it
to resolve the string as a qualified name (`SymbolOptions.ResolveName`), as the
Java client does by default.

A suite that finds failing test cases exits non-zero. That is the normal
outcome while the MDKs have defects, and the script carries on with the next
suite. A suite that records no results at all points to a build or setup
problem, and the script says so.

## 5. Read the results

Everything goes to `test-suite/results/`, which git does not track:

| File | Contents |
|---|---|
| `report-all.md` | The report: the MDK versions tested, a pass / fail / unsupported / error summary per matrix and suite, the result of every test case, and the reason for every non-pass |
| `<suite>.csv` | One row per test case: `suite,matrix,id,outcome,detail` |
| `<suite>.version.json` | The MDK commit, standard library and toolchain the suite ran against |
| `logs/<suite>.log` | The suite's full console output |

`report-all.md` is regenerated at the end of every run from all the CSVs
present, including suites not run this time. To regenerate it by hand:

```sh
./report.py --details > results/report-all.md   # as run-all.sh does
./report.py --csv                               # the merged table as CSV
```

Outcomes:

- **pass**: the API returned the expected value.
- **fail**: the API returned something else, or did not list the element where it should be visible.
- **unsupported**: the API offers no way to read the property at all.
- **error**: the test itself broke.

## 6. The derived-property census

Besides the matrices, the suite counts how much of the metamodel's derived
properties each MDK answers. `data/gen_census.py` takes every property the
Pilot's `SysML.ecore` marks `derived="true"` (328), the concrete metaclasses
that carry each, and two corpora: the matrices' models (`matrix-models`) and the Pilot's
example and training models. It writes `data/census/derived-properties.json`.
Each census adapter loads a corpus as one model, walks every element as
written (owned relationships that are not implied, and their owned related
elements), and reads each derived property the element's metaclass carries:
a non-empty value, an empty one, or no answer.

```sh
cd test-suite
./run-census.sh                       # pilot-java, sysml-toolkit-rs, opensysml-go-props
./run-census.sh sysml-toolkit-rs      # one census
python3 data/gen_census.py            # regenerate the property list and corpora
```

| File | Contents |
|---|---|
| `results/census-report.md` | The MDK versions, the corpora, per-MDK counts, the properties that differ from the Pilot's, the element sets, and every property's counts |
| `results/census-<suite>.json` | Counts per property and metaclass: carriers, non-empty, empty, unanswered, error |
| `results/census-<suite>.version.json` | As for the matrices |
| `results/census-values-<suite>.json` | Phase 2: every element's values, for the corpora `CENSUS_VALUES` names (default `matrix-models`) |

Phase 2 compares the values themselves, not only whether there are any.
`./census_values.py` matches each MDK's elements with the Pilot's, from the
document roots down by metaclass and name, and compares every property both
answer: equal, equal but for order, or different. It compares the model as
written, as the census walks it: elements an MDK adds outside that set
(implied relationships, elements added by resolution) are left out of both
values. Its report is `census-values-SNAPSHOT.md`. For each property it lists
how often the values differ, and which items most often appear on only one side.

```sh
./census_values.py > /tmp/values.md           # from the results of ./run-census.sh
CENSUS_VALUES=matrix-models,pilot-examples ./run-census.sh   # also the Pilot examples (large dumps)
```

The adapters are `CensusTest.java`, `tests/census.rs` and `census_test.go` in
the suites' directories; each runs only when `CENSUS` is set, so `run-all.sh`
skips them. The Pilot is the reference column, compared over the metaclasses
both MDKs have elements of. It is a reference, not the truth: it answers some
derived properties empty everywhere (the report lists them as another MDK
filling more).

## Changing or adding matrices

Each matrix is generated by a script in `test-suite/data`. Edit the generator,
not the generated files, and rerun it:

```sh
cd test-suite/data
python3 gen_a20.py      # writes matrices/A20.md and cases/A20.json
```

A matrix has a model (`data/models/<ID>.sysml`), a generated matrix
(`data/matrices/<ID>.md`) and generated test cases with their expected values
(`data/cases/<ID>.json`). Every suite runs every `data/cases/*.json`. A new
`check` kind needs an adapter in each suite. `DISCUSSIONS.md` records the design
decisions and findings for each matrix.

# overview of the tests.

## MDKs to be tested
The MDKs to be tested will be built locally. Versions released under package managers are not used.

## Test matrices
The test matrices define what each test case tests. It defines a set of columns, each specifying
an option for input condition. Each row has a unique test case ID, and has a "x" mark on the column
that the test case will address.

The following is a simplified example. The real matrices are in
`test-suite/data/matrices/`.

### Matrix A10 - part usages

|ID|can read name|can get type|appears in package|appears in part def|
|--|:-----------:|:----------:|:----------------:|:-----------------:|
|A10-001|x| |x| |
|A10-002| |x|x| |
|A10-003|x| | |x|
|A10-004| |x| |x|

In this example test "A10-001" will test that you can read the name of a part usage that appears as a member of a package.
