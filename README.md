This service exposes hypixel profile data in smal easy to consume chunks.  
It caches each profile (split into parts) seperatetly in redis to safe bandwith and time.



## Configuration
See appsettings.json all of the settings in there can be overwritten by enviroment variables.  
The container port is `8000` it runs as nonroot user.

## SkyBlock profile storage

`latest_skyblock_profiles` holds the last known data of each profile member and of the shared part of each profile (`part` =
zero uuid). It replaces `hypixel_skyblock_profiles`, which kept a full JSON row per change for ever although only the
newest one was read.

| Setting (env var) | Default | Effect |
| --- | --- | --- |
| `PROFILE_CACHE__TTL_DAYS` | 90 | Rows expire this long after the last write. Set on every insert, so a change applies to new writes without an `ALTER TABLE`. Values outside 1 to 7300 are logged and replaced by 90. |
| `PROFILE_CACHE__READ_LEGACY_TABLE` | true | Also reads `hypixel_skyblock_profiles` and copies a row from there when it is newer or the only one. With `false` nothing touches the old table. The service never creates or writes it. |

The version with the highest `lastchange` (newest timestamp inside the profile) wins, as in the old table. It is a
clustering key, so an incomplete or late response can only add a row behind the newest one. Each write deletes the
versions before its own in the same batch; a row left behind the newest one goes with the next newer write or its TTL.
Versions with the same `lastchange` are the same row, there the later request to Hypixel wins (write timestamp = time
of the request).

A row that is served without a refresh is rewritten once it is older than a sixth of the TTL (15 days). A read of a
member does the same for the shared part of its profile, by the age of that row. A profile read at least every 75 days
therefore stays, also when it did not change or Hypixel no longer returns it. A profile nobody read for longer is
fetched from Hypixel again on the next request. The shared part alone cannot be fetched, a request for it answers 404 until a member is requested.

Table options, set when the service creates the table:

- Leveled compaction. Versions are replaced all the time and read by key, and leveled compaction drops replaced ones
  soonest. Time window compaction would keep them until their window expires, and the write timestamps of copies
  (0) and renewals (old save time + 1 ms) do not follow the clock. They are that low so that a refresh or an erasure at
  the same time wins.
- `gc_grace_seconds` 864000 (10 days). Expired rows would allow less, but player erasure deletes rows, and a replica that
  missed the delete must be repaired within this time or the deleted data comes back. Repair at least weekly.

### Moving off `hypixel_skyblock_profiles`

1. Add `latest_skyblock_profiles` to the player export (`scripts/player-export-cql.py` in SkyIndexer) and cover both
   tables in player erasure. An erasure that only clears the new table still leaves the old row to be served.
2. Deploy with the defaults. The CQL role needs CREATE on the keyspace, which every earlier start already used.
   `Could not create latest_skyblock_profiles` in the log after the first profile request means that the service keeps
   answering from the old table and Hypixel but stores nothing. Fix the cause and restart.
3. Check that the new table is written and read before going on:
   - `sum(increase(sky_profiles_stored_writes_total{result="stored"}[1h]))` is above zero and `{result="failed"}` is zero.
   - `sum(increase(sky_profiles_stored_reads_total{table="latest"}[1h]))` is above zero.
   - The log has no `Profile read from latest_skyblock_profiles rejected`.
4. Watch `sum(increase(sky_profiles_stored_reads_total{table="legacy"}[1d]))`. It counts profiles that came from the
   old table. Continue when it levelled off; it does not reach zero, because players return after a long break. For those the
   next step costs one Hypixel request. Lost are only profiles Hypixel no longer returns, and the shared part of a
   profile until one of its members is requested.
5. Set `PROFILE_CACHE__READ_LEGACY_TABLE=false` on all pods, repeat the checks of step 3 and wait a few days. Watch errors and
   Hypixel request volume. The setting can be switched back until the table is dropped. Do this within the TTL
   after step 2: later, a profile that expired in the new table would come back in an older version from the old one.
6. Drop `hypixel_skyblock_profiles`. With `auto_snapshot` on, Scylla keeps the data as a snapshot: the space is only free
   after `nodetool clearsnapshot` for that table on every node.

The counters appear after the first stored read or write of a pod.

A rollback to an older image before step 6 reads and writes the old table again and misses what was written since step 2
until the next refresh. After the next deploy the newer row of both tables wins, so nothing has to be copied, but the
fallback must be on and step 4 starts again. Only when both tables have the same `lastchange` does the new table win,
even if the old one was written later; the next refresh corrects that. After step 6 an older image recreates the old table empty.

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
