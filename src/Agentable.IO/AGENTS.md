# Agentable.IO development guidelines

## Workbook integrity

- Check for formulas before accessing cell values, including headers and columns scheduled for deletion. Reject unsupported cell types even when dropping the column.
- Preserve literal text through ClosedXML reads and writes. Test leading apostrophes, leading zeros, surrounding spaces and text beginning with `=`.
- Keep blank cells blank when applying XML defaults. During conversion, check numeric precision if either the source or target type is `long` or `ulong`.
- Treat signatures as evidence of the last confirmed layout. Read types and constraints from XML. Never invent signatures for an untracked workbook.
- Report the original field and physical address after a rename or reorder. For an added field, report its target name and the original row, such as `Data!2:2`.

## Workbook replacement

- Share candidate verification between preview and apply. Serialize in memory, reopen the candidate and compare headers, signatures, row numbers and effective values before publication.
- Keep lock and conflict checks in the publication path. Compare the current file with the original bytes even when their lengths match. On conflict, leave the latest workbook and backup directory untouched.
- Use a temporary file beside the workbook, preserve the original bytes in the backup and clean up temporary files on failure.
- Exercise [workbook integrity checks](../../docs/verification.md#workbook-integrity) with real XLSX files in temporary directories. Review `WorkspaceTests` and `MigrationTests` for regression cases.
