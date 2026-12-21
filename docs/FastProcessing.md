# Deferred reading fixture checks

The Mac bridge and Go proxy must both speak protocol 2. A legacy proxy paired
with the new bridge completed TLS but failed the authenticated LIST test.
The new readiness probe expects 0x82, so a legacy ping cannot make a new proxy
healthy. This compatibility failure does not establish the cause of the
original waiting-for-reader report.

## Reproduction

Use an isolated checkout with no real profile or credentials. Build both Mac
bridge variants and a matching test image. The desktop scripts check the
image ID, so use the same local fixture tag for the launcher and all tests.
Avoid replacing a deployed tag. Run the following in the server directory.

```sh
go vet ./...
go test -race ./...
dotnet build bridge
python3 test_fast_processing.py
python3 test_fast_processing.py --scale
python3 integration.py --desktop
python3 test_verified_cache.py
python3 test_desktop_agent.py
```

The Python fixtures generate a private WAL profile, certificates and account.
The scale run creates up to 100,000 small extra attachment blocks and 100,000
extra catalog candidates. Allow time for file creation and cleanup. Readiness
starts at bridge launch and ends at the authenticated ping. First FETCH uses a
518-byte reconstructed message. Inventory time includes path enumeration,
checkpoint writes and a second coverage pass. Only unique block IDs qualify.
The test kills a worker after its first checkpoint and also starts another
reader after a complete run.

## Inventory scale

These runs added cache candidates with missing direct files. The extra blocks
live in the attachment tree. Each build enumerates it twice and opens only the
fixed header of each unknown or changed block. Times include concurrent test
activity and changes to the benchmark layout. Use the counts for comparisons.

| Catalog rows | Attachment files | Cold ready | Warm ready | Cold first FETCH | Headers read after restart | Discovery |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,019 | 1,004 | 0.93 s | 0.96 s | 102 ms | 0 | 1.85 s cold |
| 10,019 | 10,004 | 1.92 s | 2.11 s | 118 ms | 9,748 | 17.74 s resumed |
| 100,019 | 100,004 | 33.38 s | 33.53 s | 384 ms | 99,748 | 587.49 s resumed |

For both interrupted builds 256 file headers survived in the checkpoint.
The 100k run recorded 200,008 visits for 100,004 files. All three completed
inventories required zero header rereads on the next unchanged run. For 100k
files, that validation pass still took 213.30 seconds in the background.
The bridge was ready in 15.09 seconds and the first FETCH took 140 ms.
An earlier run
exceeded the three-minute test deadline. The rerun spread files across 100
subdirectories and avoided one redundant open per new block. Discovery can
still take minutes. The run demonstrates linear visit counts, with substantial
variation in elapsed time. It does not measure large attachment throughput.

## Observations

On the 19-row fixture the original cold scan ran 13 native and six cache
checks and walked the attachment tree. Six messages passed. The new reader
publishes 17 metadata candidates, including unsupported or missing content.
UID-only requests can succeed for those candidates. Clients must handle NO
on a content request. A failed message stays visible and does not prevent
separate reads of the others.

In one loopback run with concurrent test activity the proxy reached readiness
in 2.91 seconds cold and 2.74 seconds warm. First full FETCH took 426 ms
and 322 ms respectively. Restarting the proxy took 634 ms to recover with
the same UIDs and no catalog capture. A separate interrupted bridge literal
test reconnected in 693 ms. These are individual timings on generated data,
not production capacity estimates.

A disposable MailArchiver 2612.1 with PostgreSQL 17 used the generated
certificate as a trust anchor and the IMAP host name in its SAN. With one
attachment absent, Full Sync stored four Folder-10 messages and one
Recovered/Cache message. After restoring the attachment under another name,
Quick Sync started discovery and retained five archived messages. A second
Quick Sync stored the sixth. Full Sync then retained six. These counts came
from the temporary archive database. They do not prove that unrelated
Message-ID revisions will survive duplicate filtering.

The route test cuts a TLS client during a literal and reconnects via another
loopback endpoint. Real sleep/wake, VPN routing and certificate rollout still
require an isolated network rehearsal. Keep server identity verification on.
