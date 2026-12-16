# Test development guidelines

## Functional and regression tests

- Use [TestWorkspace](Agentable.Tests/TestWorkspace.cs) and real XML and XLSX files for file behavior. Keep writes in temporary directories and copy example data before editing it. Never run destructive tests on user tables.
- For rejected writes, compare source bytes, backup contents and temporary files. Include same-length changes when testing conflicts.
- Test migration preview and apply with the same inputs. Check impact, original error coordinates and the distinction between physical blanks and effective defaults. Cover publication failures separately because preview skips lock and conflict checks.
- Follow the [verification guide](../docs/verification.md) for the Release commands and checks relevant to each change.

## Protocol tests and benchmarks

- Maintain [Example.proto](Agentable.Tests/Fixtures/Example.proto) independently of the generator. Check the intended contract before editing the fixture. Never regenerate the expected file from the implementation under test.
- Keep [ConfigConsumer](ConfigConsumer/ConfigConsumer.csproj) independent of production projects. Compile the protocols produced by the installed CLI and round-trip the generated data through Google.Protobuf. Run it through [verify.ps1](../scripts/verify.ps1).
- Run [benchmarks](../docs/performance.md) separately from functional tests. Keep input creation, hash checks and restoration outside the timed CLI operations.
- Keep generated protocols, consumer builds, backups and benchmark output out of commits.
