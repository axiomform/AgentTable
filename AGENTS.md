# Agentable development guidelines

Agentable is a .NET 10 tool for configuration tables. Read [docs/v1.md](docs/v1.md) first. The workspace directory and the CLI process's current directory are independent.

## Language and Documentation

- Reply in the user's language unless they request another language.
- Use English for code, identifiers, comments, logs, exceptions, diagnostics, and Git commit messages.
- Write all project documentation in English, including architecture documents, API documentation, agent instructions, skills, and supporting documents.
- Create only documentation needed to develop, test, or maintain the project. Leave public-facing overviews, showcases, and end-user guides for a separate publication task.
- Preserve the original language of third-party code, licenses, generated content, external diagnostics, and user data.

## Design boundaries

- Do not maintain backward compatibility. When syntax changes, do not add or retain code that supports or detects the old syntax.
- XML is the sole source of schema definitions. Each table pairs `Name.table.xml` with `Name.xlsx` in the same directory. Discover tables recursively within the workspace. Do not add a manual registry.
- The `Data` worksheet contains only field names and scalar values. Preserve source row and column locations. Never guess column names, discard data, silently convert values, or evaluate cell formulas.
- Specify each migration operation explicitly. Preview the migration, check for file conflicts before writing, and save a backup. Validation and generation must leave source files unchanged.
- The generator accepts only validated tables. Generate `.proto` files with the embedded Scriban template and write ProtoJSON separately. Never invoke protoc or generate C# in production code. MCP, migration expressions, and nested fields are outside the scope of V1.
- Keep argument handling and result presentation in the CLI, business rules in Core and Application, and file handling in IO. Manage new dependencies centrally in `Directory.Packages.props`.

## Verification

- From the repository root, run `dotnet build Agentable.slnx -c Release` and `dotnet test Agentable.slnx -c Release`.
- When changing templates or JSON, check the reference schema and Google.Protobuf round-trip tests in `tests/Agentable.Tests`. Tests may use protoc.
- When changing writes or migrations, use temporary directories to test previews, failures that leave files unchanged, preservation of original values, and explicit operations. Never run destructive tests on user tables.
- Keep documented commands in sync with the CLI. Exclude build caches, backups, and test output from commits. Follow the Git conventions in `.agents/skills/git/SKILL.md`.
