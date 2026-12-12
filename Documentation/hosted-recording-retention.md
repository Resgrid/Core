# Hosted recording retention after a restore

Use a persistent shared directory for the recording retention journal. Keep it outside the Core database backup and restore process, including when Core runs on multiple instances. Every Core host and worker that handles recording evidence or department deletion must use the same directory and key. Restrict access to the service identity and retain the latest journal independently of older database backups.

- `RESGRID:HostedDispatchLanguageConfig:EvidenceRetentionJournalDirectory` is the absolute path to the shared directory. The storage must support exclusive file locks, atomic replacement, and persistent writes.
- `RESGRID:HostedDispatchLanguageConfig:EvidenceRetentionJournalKey` is a base64-encoded 32-byte signing key. Store it in the deployment secret store. Preserve the key with the journal recovery procedure.
- `RESGRID:HostedDispatchLanguageConfig:EvidenceRestoreInProgress` is normally false. Set it to true in the restored environment before starting Core or its workers.

Take ordinary file endpoints offline while deploying migration 498 and upgrading any older Core hosts that can serve files. Then run the Resgrid Console with `--HostedEvidenceRecovery --DepartmentId=<id> --Seed` against the current database for each department with existing hosted recording history. Seeding registers decisions and records still present in Core. An older deletion with no surviving record cannot be reconstructed.

For a restore, keep the restored environment isolated from operators, inbound traffic, and workers. Connect the Console to the restored Core database and use the latest independently retained journal. With the restore gate enabled, run `--HostedEvidenceRecovery --All` and verify success for every expected department. Repeated replay is safe. Investigate missing journals, signature failures, or conflicting identifiers before letting the restored system accept traffic. Resume Core and the workers with the gate disabled after successful replay. Carrier deletions that still need confirmation resume through the existing recording worker.

The journal holds retention decisions, call lineage, and carrier references needed to apply deletions. Audio and transcripts stay in Core’s evidence storage. Recovery of held audio depends on the copies still available in the backup or at the carrier.

## Historical attachments

Migration 498 marks recordings whose attachment ID matches a same-case intake session or carrier manifest. Ordinary attachment reads, badge counts, and signed links exclude those rows. It also quarantines likely historical recordings on voice-intake calls when a trusted link is missing. Inventory the two classifications using the `IsPrivateVoiceRecording` and `IsUnverifiedVoiceRecording` attachment columns and the originating call's department. An ambiguous attachment remains unavailable through ordinary file access. Case expiry purges verified copies and leaves ambiguous candidates for provenance review. Department closure removes both classifications as part of departmental erasure.

The authorized evidence screen reports when a verified historical file needs protected data migration. Use the approved department key and migration workflow for that file.
