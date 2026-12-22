# Verifying AgentTable

## Release checks

Run these commands from the repository root with the .NET 10 SDK.

```powershell
dotnet build AgentTable.slnx -c Release
dotnet test AgentTable.slnx -c Release
```

The [solution](../AgentTable.slnx) builds the CLI, libraries, tests and benchmark harness. `dotnet test` runs [AgentTable.Tests](../tests/AgentTable.Tests/AgentTable.Tests.csproj). The [independent consumer](#independent-consumer) needs generated protocols and runs separately. Benchmarks are optional.

## Checks by change

Use the [V1 acceptance criteria](v1.md#acceptance-criteria) to select regression cases. The test classes below run as part of the Release checks. For changes to generated output, packaging or CLI integration, also run the [installed CLI checks](#installed-cli-checks).

| Change | Coverage to review |
|---|---|
| Discovery, XML, scalars or constraints | [WorkspaceTests](../tests/AgentTable.Tests/WorkspaceTests.cs) and [ValidationTests](../tests/AgentTable.Tests/ValidationTests.cs) cover schema errors, cell locations and uniqueness. |
| [V2 types and layouts](v2.md) | [TypeSchemaTests](../tests/AgentTable.Tests/TypeSchemaTests.cs) and [CompositeTests](../tests/AgentTable.Tests/CompositeTests.cs) cover scope, shared definitions, enums, arrays, physical signatures, defaults, migrations and nested output. |
| [V3 workspace and generation](v3.md) | [WorkspaceSettingsTests](../tests/AgentTable.Tests/WorkspaceSettingsTests.cs) checks YAML, target visibility and CLI selection. [TargetExportTests](../tests/AgentTable.Tests/TargetExportTests.cs) covers recursive filtering, matching protocol and data, stale files, manifest ownership and failures across targets. |
| [V4 constraints](v4.md) | [PresenceTests](../tests/AgentTable.Tests/PresenceTests.cs) checks absence, clear operations and compiled presence. [ConstraintTests](../tests/AgentTable.Tests/ConstraintTests.cs) covers patterns, both array layouts, typed keys, grouped sequences and row limits. [ReferenceTests](../tests/AgentTable.Tests/ReferenceTests.cs) covers scoped indexes, global uniqueness, reverse edges, revisions, repairs and migration failures. |
| [V5 declarations and CLI](v5.md) | [SchemaDocumentTests](../tests/AgentTable.Tests/SchemaDocumentTests.cs) covers bound renames, numbering, reservations and original rule indexes. [SchemaCliTests](../tests/AgentTable.Tests/SchemaCliTests.cs) checks single commands, strict JSON, operation guards, restore and recovery. |
| [V6 references and localization](v6.md) | [Reference views](../tests/AgentTable.Tests/ReferenceViewTests.cs) check display binding, revision scopes, detail addresses and review sheets. [Catalog tests](../tests/AgentTable.Tests/LocalizationTests.cs) check evidence, states, writes and output ownership. [Schema tests](../tests/AgentTable.Tests/LocalizationSchemaTests.cs) check locale and target policies, shared bounds and file reservations. [Migration tests](../tests/AgentTable.Tests/LocalizationMigrationTests.cs) reconstruct literals and defaults from an isolated copy. |
| V5 migration planning | [SchemaChangeTests](../tests/AgentTable.Tests/SchemaChangeTests.cs) checks input revisions, shared workbooks and final-state validation. [SchemaWorkflowTests](../tests/AgentTable.Tests/SchemaWorkflowTests.cs) covers nested fills, promotion, relayout, key changes, enum retirement and target projections. |
| Grouped publication | [SchemaTransactionTests](../tests/AgentTable.Tests/SchemaTransactionTests.cs) covers backup integrity, late locks, dependency conflicts, rollback, interrupted stages and preservation of external changes. |
| Array worksheets | [DetailTests](../tests/AgentTable.Tests/DetailTests.cs) checks owner keys, element positions, changes to array data and migrations. The independent consumer compares equivalent repeated fields stored in different layouts. |
| Workbook reads, edits or replacement | [WorkspaceTests](../tests/AgentTable.Tests/WorkspaceTests.cs) and [MigrationTests](../tests/AgentTable.Tests/MigrationTests.cs) cover literal values, backups, locks and stale saves. |
| Row previews and batches | [RowEditTests](../tests/AgentTable.Tests/RowEditTests.cs) checks file and standard input, final-state validation, source positions, both array layouts, conditional writes and one backup per batch. |
| Row queries | [QueryTests](../tests/AgentTable.Tests/QueryTests.cs) checks pagination, counts, exact filters, projections, revisions and defaulted paths. |
| Invalid data repair | [RepairTests](../tests/AgentTable.Tests/RepairTests.cs) covers diagnostic literals, exact locations, rejected partial repairs, detail links and safe replacement. |
| Signatures or migration plans | [MigrationTests](../tests/AgentTable.Tests/MigrationTests.cs) and [CliTests](../tests/AgentTable.Tests/CliTests.cs) cover explicit operations, original coordinates and preview impact. |
| Commands, CLI JSON or diagnostics | [CliTests](../tests/AgentTable.Tests/CliTests.cs) and [ValidationTests](../tests/AgentTable.Tests/ValidationTests.cs) cover arguments, output streams, exit codes, error order and limits. |
| Scriban template, protocol or ProtoJSON | [GeneratorTests](../tests/AgentTable.Tests/GeneratorTests.cs) check the reference schema, file option ordering and escaping, eight scalar types, defaults and staging. The independent consumer tests the actual generated schemas. |
| Packaging, path resolution or CLI integration | [verify.ps1](../scripts/verify.ps1) installs the local package and invokes it from a separate directory. |
| Performance | Run the relevant [benchmark scenarios](performance.md) after functional checks pass. |

## Workbook integrity

Use [TestWorkspace](../tests/AgentTable.Tests/TestWorkspace.cs) to create real XML and XLSX files in a temporary directory. Reopen the workspace after editing XML. Never run destructive tests against user tables. Copy example files before modifying them.

- For previews and rejected migrations, compare the file list and original bytes, including any existing backups. `MigrationTests.RejectMigration` exercises both preview and apply for invalid candidates.
- For publication failures, test an Excel lock and a same-length change to the source bytes. Preview can succeed while publication fails. Check that the latest source bytes remain intact and that a rejected write or completed rollback leaves no new backup or temporary file.
- For schema batches, compare every original XML and XLSX file after restore, including files created or retired in the forward change. Simulate a failure after a replacement and an interrupted rollback. Check that the journal blocks normal access and recovery preserves unknown versions while retaining the backup.
- For a successful migration, compare preview and apply impact on identical inputs. Check the backup against the original bytes. Reopen the result and check the layout, signatures, row positions and values. Inspect physical cells when a blank and an explicit default would read back identically.

## Reference protocol

[AgentTable.Tests](../tests/AgentTable.Tests/AgentTable.Tests.csproj) compiles [Fixtures/Example.proto](../tests/AgentTable.Tests/Fixtures/Example.proto) with Grpc.Tools. `GeneratorTests` compares the rendered schema with the fixture and parses generated ProtoJSON using the compiled type. Review changes to the fixture against the [output contract](v1.md#generated-files) independently of the template.

## Installed CLI checks

Run the same script as [Windows CI](../.github/workflows/verify.yml) with PowerShell 7.3 or later.

```powershell
pwsh -File ./scripts/verify.ps1
```

1. The script builds and tests in Release, packs the CLI from a fresh publish directory, installs it from a temporary local feed and compares the installed assembly hash with the build.
2. It copies [GameConfig](../examples/GameConfig) into a temporary workspace. From another directory, it checks that `workspace show` reports the configured package and C# namespace and resolves the [target paths](../examples/GameConfig/agenttable.yaml) from the workspace. Each target exports five business tables with fourteen rows. The client gets English and Simplified Chinese bundles and the server gets English only.
   The script checks all nine translations, resolves stage 42 across both array layouts, then previews and applies the [translation batch](../examples/translation-changes.json) with a matching revision.
3. It inspects the [Stage rules](../examples/GameConfig/Stages/Stage.table.xml) and [global rule](../examples/GameConfig/Resource.rules.xml). It previews a Skill batch from a file and applies it from standard input with a matching revision. It adds a monster that uses the new skill and updates stage 42 to clear a self reference and edit both array layouts.
4. It locates six uses of `ItemStack.count` in two workbooks. The [example V5 batch](../examples/schema-changes.json) renames and converts the shared member, fills a new member, adds an enum symbol and adds a table rule. It compares file hashes across preview, applies the same operations with `planRevision` and checks the backup manifest.
5. It validates five business tables and two catalogs, redirects a single client export relative to the process directory, then runs `generate --all-targets`. It compares workspace paths and file hashes before and after validation and generation, checks that no `AGENTS.md` appeared at the workspace root and verifies a 64-bit price in each target's ProtoJSON.
6. It builds the independent consumer separately for each target, previews and applies a grouped restore, verifies the original source hashes, then adds a Chest schema and creates its missing workbook before validating again.
7. [The localization fixture](../scripts/verify-localization.ps1) creates an isolated workspace, confirms translations in reverse key order, resolves a reward, writes a review copy and exports both targets. The script checks the source hashes before cleanup. A `finally` block removes the temporary directory.

## Independent consumer

[ConfigConsumer](../tests/ConfigConsumer/ConfigConsumer.csproj) has no AgentTable project references. It stays outside the solution because its build needs the actual `.proto` files. The script passes their directory as the `ProtocolDir` build property and the ProtoJSON directory and target name as runtime arguments. Separate build directories prevent the two definitions of the same message from colliding.

The build compiles the generated schemas, including the shared ItemStack, Rarity and Localization protocols. The [consumer](../tests/ConfigConsumer/Program.cs) imports the configured `GameSDK.Config` namespace and checks that the Protobuf descriptor still names `game.config.StageRow`. The client round-trips both language bundles, checks the optional item description and renders the revised reward notification using the migrated quantity. The server checks that only the three English stage names reach its bundle.

With `PilotTarget` set to `client` or `server`, the same project compiles [the localization pilot](../tests/ConfigConsumer/LocalizationPilot.cs) against the generated quest protocols. It checks the exact key order and field presence, parses and reformats each bundle, and renders an English and Simplified Chinese quest with its NPC, dialogue and pickup count. The server checks its source-only diagnostic keys. The fixture does not require a game runtime.

At runtime, the consumer uses Google.Protobuf to parse, format and reparse all sixteen rows, including the two added by the script. It checks the field descriptors for the client-only Stage icon and server-only ItemStack weight, then checks their values. It verifies that `quantity` keeps field number 2 as `int64`, `bonus` gets number 6, the filled values survive both array layouts and `EPIC` has number 4. It also verifies message equality, default presence, the absence of a cleared reference, an explicit optional false value, shared and local types and arrays. It builds primary key dictionaries, resolves a monster's level, skill and reward, and checks that the boss reward matches the entry cost for the next chapter. These lookups belong to the consumer.

`AgentTable.Tests` and `ConfigConsumer` use the protoc bundled with the Grpc.Tools version in [Directory.Packages.props](../Directory.Packages.props). No global protoc is required. Production code leaves compilation to consumers. Check generated schemas with the consumer's toolchain for proto3 optional support and field naming rules. For example, protoc 3.21.12 rejected `sell_price` and `sellprice` together in earlier testing, while 35.1 accepted them.
