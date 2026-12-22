This service exposes hypixel profile data in smal easy to consume chunks.  
It caches each profile (split into parts) seperatetly in redis to safe bandwith and time.



## Configuration
See appsettings.json all of the settings in there can be overwritten by enviroment variables.  
The container port is `8000` it runs as nonroot user.

## SkyBlock profile storage

`latest_skyblock_profiles` holds the last known data of each profile member (and one row per profile for the shared
part, `part` = zero uuid). A refresh overwrites the row, so there is no history. It replaces
`hypixel_skyblock_profiles`, which kept a full JSON row per change for ever although only the newest one was read.

| Setting (env var) | Default | Effect |
| --- | --- | --- |
| `PROFILE_CACHE__TTL_DAYS` | 90 | Rows expire this long after the last write. Set on every insert, so a change applies to new writes without an `ALTER TABLE`. Values outside 1 to 7300 are logged and replaced by 90. |
| `PROFILE_CACHE__READ_LEGACY_TABLE` | true | Reads `hypixel_skyblock_profiles` when the new table has no row and copies what it serves. With `false` nothing touches the old table. The service never creates or writes it. |

A row that is served without a refresh is rewritten once it is older than a sixth of the TTL (15 days). A profile
read at least every 75 days therefore stays, also when it did not change or Hypixel no longer returns it. A profile
nobody read for longer is fetched from Hypixel again on the next request (the shared part only when a member is requested).

Table options, set when the service creates the table:

- Leveled compaction. Rows are overwritten and read by key, and leveled compaction drops replaced versions soonest.
  Time window compaction would keep one copy per window until the window expires, and the write timestamps set by
  the service (copies use 0, so that they lose against a concurrent refresh) do not follow the clock.
- `gc_grace_seconds` 864000 (10 days). Expired rows would allow less, but player erasure deletes rows, and a replica that
  missed the delete must be repaired within this time or the deleted data comes back. Repair at least weekly.

### Moving off `hypixel_skyblock_profiles`

1. Add `latest_skyblock_profiles` to the player export (`scripts/player-export-cql.py` in SkyIndexer) and cover both
   tables in player erasure. An erasure that only clears the new table is undone by the next fallback read.
2. Check that the service's CQL role may create tables in the keyspace, then deploy with the defaults. After the first profile
   request the log must not contain `Could not create latest_skyblock_profiles`; if it does, the service keeps
   answering from the old table and Hypixel but stores nothing. Fix the cause and restart.
3. Watch `sum(increase(sky_profiles_legacy_reads_total[1d]))`. It counts reads that only the old table could answer.
   It appears after the first profile request of a pod. Continue when it levelled off; it does not reach zero, because
   players return after a long break. For those the next step costs one Hypixel request. Lost are only profiles Hypixel
   no longer returns, and the shared part (zero player uuid) of a profile until one of its members is requested.
4. Set `PROFILE_CACHE__READ_LEGACY_TABLE=false` on all pods and wait a few days. Watch errors and Hypixel request
   volume. The setting can be switched back until the table is dropped. Do this within the TTL after step 2: later, a
   profile that expired in the new table would come back in an older version from the old one.
5. Drop `hypixel_skyblock_profiles`. With `auto_snapshot` on, Scylla keeps the data as a snapshot: the space is only free
   after `nodetool clearsnapshot` for that table on every node.

A rollback to an older image reads the old table again, which misses everything written since step 2. After step 5 it
recreates the table empty.

## External CQL PEM migration

Core 0.7.5 accepts `CASSANDRA__TLS__CA_CERT_PATH`, `CASSANDRA__TLS__CERT_PATH`,
`CASSANDRA__TLS__KEY_PATH` and `CASSANDRA__TLS__SERVER_NAME`. Preserve existing
hosts, keyspace and authentication. Mount the explicitly issued `sky-client` identity's
complete chain/key and a trust bundle containing the existing CQL CA plus the shared
root; do not replace the legacy trust root. The PEM section takes precedence over
legacy PFX configuration and strictly validates the configured server name and roots.

Mount renewable PEM files without `subPath`. New physical connections reload them;
existing sessions continue uninterrupted. Core registers validated intermediates in
the workload user's CA store, without adding roots or changing machine trust. Keep
`HOME` writable and private (the container defaults to `/tmp`), and verify a fresh
connection after renewal or trust changes.

Startup and every `GET /health/ready` execute a fresh read-only CQL query against
`system.local` and read a unique absent key through the existing distributed cache.
Both operations share a five-second deadline, including initial connection creation.
Readiness returns 200 on success and 503 on failure; startup fails if its check fails.
The probes do not instantiate the business cache service or fetch upstream profiles.

Internal HTTP 8000, `redis_host` cache configuration, Proxy HTTP and public SkyCrypt
HTTPS behavior remain unchanged. No Kafka connection is used by this service.
Internal TLS activation is deferred because managed traffic already uses Cilium WireGuard.
The Docker build runs normal Debug tests before Release publication; Release excludes
the service's test sources.
