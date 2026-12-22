# AgentTable development guidelines

AgentTable is a .NET 10 tool for configuration tables. Read [docs/v1.md](docs/v1.md) first. See [V2](docs/v2.md) for structured types, [V3](docs/v3.md) for workspace settings and export targets, [V4](docs/v4.md) for presence and validation rules and [V5](docs/v5.md) for schema edits and grouped recovery. The workspace directory and the CLI process's current directory are independent.

Before editing a file, read the applicable `AGENTS.md` files from the repository root through its directory. For changes across modules, check each affected path. Local instructions cover [workbook IO](src/AgentTable.IO/AGENTS.md), [generation](src/AgentTable.Generator/AGENTS.md) and [tests](tests/AGENTS.md).

## Language and documentation

- Reply in the user's language unless they request another language.
- Use English for code, identifiers, comments, logs, exceptions, diagnostics, and Git commit messages.
- Write all project documentation in English, including architecture documents, API documentation, agent instructions, skills, and supporting documents.
- Create only documentation needed to develop, test, or maintain the project. Leave public-facing overviews, showcases, and end-user guides for a separate publication task.
- Preserve the original language of third-party code, licenses, generated content, external diagnostics, and user data.

## Module boundaries

| Module | Responsibility |
|---|---|
| Core | Domain types, scalar and schema rules, target projection, layout comparisons and migration plans |
| IO | YAML, XML and XLSX handling, workbook verification, backups and safe source file replacement |
| Application | Workspace discovery, table access and coordination of operations |
| Generator | Protocol rendering, ProtoJSON serialization, output staging and publication |
| CLI | Argument parsing, command dispatch, diagnostics and result presentation |

Manage dependency versions centrally in [Directory.Packages.props](Directory.Packages.props).

## Design boundaries

- Do not maintain backward compatibility. When syntax changes, remove obsolete syntax and aliases. Do not add or retain code that supports or detects them.
- XML is the sole source of schema definitions. Each table pairs `Name.table.xml` with `Name.xlsx` in the same directory. Discover tables recursively within the workspace. Do not add a manual registry.
- The optional root `agenttable.yaml` declares the global package and target directories. Resolve YAML paths from the workspace and CLI paths from the process directory. Apply XML target visibility to exports only. Validate the full source before generating any target.
- The `Data` worksheet contains only field names and scalar values. Preserve source row and column locations. Never guess column names or mappings, evaluate cell formulas, or silently convert or discard data. Removing rows or columns requires an explicit row deletion, field drop or capacity drop.
- Preserve field numbers across schema changes. Reserve a deleted field's number and name together. Specify each migration operation explicitly and preview the migration before applying it.
- Start V5 edits from the original XML. Bind `planRevision` to the operations and all discovered inputs. Validate the combined candidate across workbooks and export targets before grouped publication. Keep the backup and pending journal if rollback cannot finish.
- Check for conflicts and save a backup when replacing a workbook. Validation and generation must leave source files unchanged. Keep repository instructions out of configuration workspaces, including `examples/GameConfig`. The CLI must leave workspace owners' instructions untouched.
- The generator accepts only validated tables. Generate `.proto` files with the embedded Scriban template and write ProtoJSON separately. Never invoke protoc or generate C# in production code. MCP, migration expressions, and nested fields are outside the scope of V1.

## Verification

- From the repository root, run `dotnet build AgentTable.slnx -c Release` and `dotnet test AgentTable.slnx -c Release`.
- For changes to the protocol template, generated output, packaging or CLI integration, also run `pwsh -File ./scripts/verify.ps1`. It runs the independent consumer outside the solution. See [verification by change](docs/verification.md#checks-by-change) for the reference schema and round-trip checks. Tests may use protoc.
- When changing writes or migrations, use temporary directories to test previews, failures that leave files unchanged, preservation of original values, and explicit operations. Never run destructive tests on user tables.
- Keep documented commands in sync with the CLI. Exclude build caches, backups, and test output from commits. Follow the [Git conventions](.agents/skills/git/SKILL.md).
