Update for 0.22: New saves use SQLite user_version=2 and retain all meaningful revisions. Reads accept versions 1 and 2. Encrypted .awflow files use SQLCipher; their SQLite header is encrypted and they require an unlocked key. All history and recovery data stays within the same encryption boundary. See WORKFLOW-MANAGER-0.22.txt.

# AutoWeaver workflow container v1 (.awflow)

Introduced in AutoWeaver 0.21.0. This is a SQLite database, not JSON with a different extension. The database has application_id 0x4157464C and user_version 1. Unsupported versions are rejected. The legacy Version=5 field describes the imported action model, independently of the SQLite container version.

## Authoritative schema

The executable DDL is in Services/WorkflowDatabase.cs.

- workflow: one row; workflow properties, revision token, content digest, and optional library-only source-file reference.
- groups: stable ID, unique ordered position, group properties.
- nests: stable ID, unique ordered position, nest properties including Auto Rotate.
- steps: stable ID, unique ordered position, foreign keys to group and nest, action properties.
- revisions: up to ten earlier committed workflow documents with timestamps and digests.

Tables use SQLite STRICT typing. Positions must be non-negative and unique. Reading requires positions to be contiguous. Group/nest membership is stored only in relational columns, not duplicated inside step properties. Each action has extensible JSON properties for selectors, recorded paths, API bindings and other typed action settings; WorkflowStore validates these on load and save. The full legacy Layout copy is not stored in the database.

## Save and recovery

SQLite transactions, synchronous=FULL and rollback journaling protect complete saves. A new file is built at a temporary path and published only after its first successful commit. Connection pooling is disabled so closed files can be copied. The normal completed workflow is one file; never copy an actively-written database without its journal. Use the app's Save Workflow As to make a consistent copy.

Before replacing existing data, the current file is validated and SQLite's backup API writes a .previous.awflow recovery copy. Earlier revisions are retained inside the transaction. Stable revision tokens reject stale-editor overwrites. From 0.21.1 the library stores only IDs and source paths in references.json, not workflow content. A missing source does not silently execute stale cached steps. View-state/history patches preserve current action data and do not authorize stale editors to overwrite it.

Opening checks the database ID/version, SQLite quick_check, foreign keys, ordered positions, content digest and workflow semantics. Digests detect unintended content changes; they are not signatures or protection against a malicious editor who can recompute them.

File > Recover Workflow restores the prior backup or a valid embedded revision to a separate named file with a new workflow ID. It never overwrites the damaged original or silently substitutes an older version for execution.

## Migration and portability

Open accepts legacy JSON and .awflow. Saving imported JSON through Save Workflow As creates .awflow and preserves the JSON original. Older hidden library copies are migrated to their known external source, or visible Documents/AutoWeaver Workflows files if no external source existed. The SQLite entry takes precedence over the old JSON; a damaged SQLite file cannot silently fall back to obsolete JSON. Filename determines display name. Copies opened on another computer receive that computer's source path in its own library, not in the portable workflow.

Internal worker queue envelopes and JSON interchange exports remain JSON; new queued requests contain source file references and execution options. Each run reloads and validates that file. A missing file is an error, never a reason to execute cached actions. The editor and both replay engines keep their existing action semantics. This redesign does not make a missing website question interchangeable with another question.

## Limits

Storage protections do not guarantee zero bugs, protect against complete disk loss, or replace off-device backups. Recovery snapshots can contain configured workflow values; protect the workflow and backup files accordingly. The new format needs AutoWeaver 0.21.0 or later.
