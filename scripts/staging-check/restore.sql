-- The final staging check's restore (docs/runbooks/railway.md, "Final staging check (M1)"): in one transaction, puts back
-- the backed-up owner_profile and owner_cv rows (deleting a row that did not exist before the check) and drops
-- the staging_check_* tables. Any error rolls the whole transaction back: the owner rows and the backup tables
-- stay as they were, and finish prints the retry command. Digests, digest_items and digest_feedback are never
-- touched. Prints row counts only, never a private value.
BEGIN;
-- A failing restore must not put the failing row's text into the PostgreSQL server logs either: terse omits
-- DETAIL/HINT/QUERY/CONTEXT from them. Only a superuser can set it, so a role that cannot apply the protection
-- fails here, before any row is touched, and the transaction rolls back whole.
SET LOCAL log_error_verbosity = 'terse';
DELETE FROM owner_profile;
INSERT INTO owner_profile SELECT * FROM staging_check_owner_profile;
DELETE FROM owner_cv;
INSERT INTO owner_cv SELECT * FROM staging_check_owner_cv;
DROP TABLE staging_check_owner_profile;
DROP TABLE staging_check_owner_cv;
SELECT 'restored_profile_rows=' || count(*) FROM owner_profile;
SELECT 'restored_cv_rows=' || count(*) FROM owner_cv;
COMMIT;
