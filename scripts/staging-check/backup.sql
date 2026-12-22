-- The final staging check's backup (docs/runbooks/railway.md, "Final staging check (M1)"): copies the owner's one
-- owner_profile row and one owner_cv row into ad-hoc tables inside the staging database. No EF migration:
-- scripts/staging-check/restore.sql drops them after a verified restore. Refuses when a backup already exists
-- (an unfinished check: run finish --result fail). Prints row counts only, never a private value.
BEGIN;
DO $$
BEGIN
  IF to_regclass('staging_check_owner_profile') IS NOT NULL
     OR to_regclass('staging_check_owner_cv') IS NOT NULL THEN
    RAISE EXCEPTION 'staging_check backup tables already exist';
  END IF;
END
$$;
CREATE TABLE staging_check_owner_profile AS TABLE owner_profile;
CREATE TABLE staging_check_owner_cv AS TABLE owner_cv;
SELECT 'backup_profile_rows=' || count(*) FROM staging_check_owner_profile;
SELECT 'backup_cv_rows=' || count(*) FROM staging_check_owner_cv;
COMMIT;
