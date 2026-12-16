# Agentable.Generator development guidelines

## Protocol and data

- Consume validated `TableData`. Keep source discovery and workbook access outside this project.
- Render `.proto` files with the [embedded Scriban template](Templates/Table.proto.sbn). Treat schema comments and cell contents as literal data. Keep ProtoJSON serialization separate.
- Preserve field numbers, reservations, XML field order and workbook row order. Keep scalar fields optional so zero, false and empty strings retain presence.
- Use lowerCamelCase field names and decimal strings for 64-bit integers in ProtoJSON. Follow the [generated file contract](../../docs/v1.md#generated-files) for encoding and layout.

## Publication and verification

- Produce deterministic UTF-8 without a BOM, use LF line endings and omit timestamps and absolute paths.
- Stage both formats for every table before replacing any destination file. Clean up pending temporary files on failure. Leave unrelated files and stale outputs untouched.
- Review [the reference protocol](../../tests/Agentable.Tests/Fixtures/Example.proto) against the contract independently of template changes. Keep protoc and generated C# in test projects.
- For output changes, check `GeneratorTests` and run `pwsh -File ./scripts/verify.ps1` from the repository root to exercise the [independent consumer](../../docs/verification.md#independent-consumer).
