BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '20min';
SELECT count(*) = 1 AS matched, min("Id") AS target
FROM mail_archiver."MailAccounts"
WHERE "Name" = :'account' AND "ImapServer" = :'host' AND "ImapPort" = :port
\gset
\if :matched
WITH m AS MATERIALIZED (
 SELECT "Id", "MessageId", "FolderName" FROM mail_archiver."ArchivedEmails"
 WHERE "MailAccountId" = :target
)
SELECT 'SUMMARY ' || json_build_object(
 'ArchivedRows', count(*),
 'RepeatedMessageIdRows', count(nullif("MessageId",'')) - count(DISTINCT nullif("MessageId",'')),
 'MissingMessageId', count(*) FILTER (WHERE nullif("MessageId",'') IS NULL),
 'TransportHeaders', count(*) FILTER (WHERE "FolderName"='Recovered/TransportHeaders'),
 'CatalogEnvelope', count(*) FILTER (WHERE "FolderName"='Recovered/CatalogEnvelope'),
 'OtherFolders', count(*) FILTER (WHERE coalesce("FolderName",'') NOT IN
     ('Recovered/TransportHeaders','Recovered/CatalogEnvelope'))
) FROM m;

WITH parts AS (
 SELECT a."Size" AS declared, a."AttachmentContentId" AS ref, c."Id" AS linked,
        c."Size" AS shared_size, octet_length(coalesce(c."Content",a."Content")) AS bytes,
        c."Hash" AS recorded
\if :deep
        ,encode(sha256(c."Content"),'hex') AS computed
\endif
 FROM mail_archiver."ArchivedEmails" e
 JOIN mail_archiver."EmailAttachments" a ON a."ArchivedEmailId"=e."Id"
 LEFT JOIN mail_archiver."AttachmentContents" c ON c."Id"=a."AttachmentContentId"
 WHERE e."MailAccountId" = :target
)
SELECT 'PARTS ' || json_build_object(
 'Attachments',count(*), 'LogicalBytes',coalesce(sum(bytes),0),
 'MissingPayload',count(*) FILTER (WHERE bytes IS NULL),
 'BrokenReference',count(*) FILTER (WHERE ref IS NOT NULL AND linked IS NULL),
 'SizeMismatch',count(*) FILTER (WHERE bytes IS NOT NULL AND
   (bytes IS DISTINCT FROM declared OR (linked IS NOT NULL AND bytes IS DISTINCT FROM shared_size))),
 'LegacyWithoutDigest',count(*) FILTER (WHERE ref IS NULL)
\if :deep
 ,'SharedHashMismatch',count(*) FILTER (WHERE linked IS NOT NULL AND
   (computed IS NULL OR computed IS DISTINCT FROM recorded))
\endif
) FROM parts;

SELECT to_regclass('mail_archiver."RawMessages"') IS NOT NULL AS has_raw
\gset
\if :has_raw
SELECT 'HASH ' || lower(r."Sha256") || ' ' || count(*)
FROM mail_archiver."RawMessages" r JOIN mail_archiver."ArchivedEmails" e ON e."Id"=r."ArchivedEmailId"
WHERE e."MailAccountId"=:target AND r."Source"='imap' AND r."Sha256" ~ '^[0-9a-fA-F]{64}$'
GROUP BY lower(r."Sha256");
\endif
COMMIT;
\echo AUDIT_DONE
\else
ROLLBACK;
\echo ACCOUNT_MISMATCH
\endif
