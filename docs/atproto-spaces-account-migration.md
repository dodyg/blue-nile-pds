# Move an account with Spaces data

Enable `Config:PDS_SPACES_ENABLED` on both hosts before moving Spaces data. The destination also requires `PDS_ACCEPTING_SPACE_IMPORTS` and `PDS_ACCEPTING_REPO_IMPORTS` for STAR imports. `PDS_MAX_REPO_IMPORT_SIZE` bounds each archive. Spaces and STAR imports are off by default.

1. Back up the source account database, actor store, and blob storage. Keep the source available for recovery until the destination is confirmed.
2. As the account owner, request `com.atproto.server.getServiceAuth` from the source for the destination's service DID and `com.atproto.server.createAccount`. Use that proof to create the existing DID on the destination. The destination account starts deactivated and generates local signing and KEM keys. Fetch its recommended DID credentials before the DID cutover.
3. Stop source writes with `com.atproto.server.deactivateAccount`. The owner can still enumerate Spaces with `com.atproto.space.listSpaces` and export the account's snapshots. Move the public repo and other public account data using the existing account migration procedures.
4. For each space the account owns, transfer `com.atproto.space.exportSpaceMeta` to `com.atproto.space.importSpaceMeta`. Transfer the owner's and participant's writer snapshots from `com.atproto.space.getRepo` to `com.atproto.space.importRepo`. Send STAR bodies as `application/vnd.dasl.star`. Import the authority metadata before its writer snapshot so the destination can rebuild the reserved records from the policy and member list.
5. Upload referenced blobs from each space. A deactivated destination with Spaces imports enabled accepts blobs whose CIDs are already linked from imported space records. Verify the expected records and digest with the destination's owner credentials. A changed repo import resets the operation log, so existing syncers should recover from a full STAR snapshot if their digest no longer matches.
6. Publish the destination PDS service endpoint and its signing and KEM public keys in the DID document. Verify the document resolves before activating the destination. Keep the old host inactive once the new host accepts writes. Destination writer notifications stay queued during staging and resume after activation.
7. After checking the destination and taking a fresh backup, turn off `PDS_ACCEPTING_SPACE_IMPORTS` when imports are no longer needed. This leaves private records and blob isolation in place.

Repeating an import with unchanged records and a source revision at or below the destination revision reuses the destination writer revision. Callback endpoints and tokens are host-local and syncers re-register after migration. Revision and membership verification should precede activation, especially when the exported policy was configured to publish records.

## Upgrade an existing host

1. Stop the Host and external writers. Take a consistent backup of the account and sequencer databases, actor stores, and blob storage. Include the SQLite WAL files if present and the current and staged KEM key files alongside each actor database. Restore the database, keys, and blobs from the same backup if recovery requires a restore.
2. The Host migrates account and sequencer databases on startup and actor databases on first open. To pre-upgrade every actor database while the Host is stopped, pass the configured actor-store directory to the offline tool.

   ```powershell
   dotnet run --project src/Tools/Migration -- 'D:\pds-data\actors'
   ```

   The tool stops on the first error and leaves completed upgrades in place. Correct the reported problem and rerun the command to skip stores already at the current schema. Use the backup to recover from a failed or damaged store before restarting the Host.
3. Start the Host with `Config:PDS_SPACES_ENABLED=true` (environment variable `Config__PDS_SPACES_ENABLED=true`). Enroll existing accounts using the KEM enrollment admin endpoint where needed. Before moving an account or replacing a published key, check its DID document for the expected signing key, KEM key, and PDS endpoint. Keep any staged KEM key until the Host confirms publication. A pending DID change or an unresolved document is a reason to keep the destination deactivated.
4. The notification worker resumes deliveries from SQLite when Spaces is enabled and the relevant account is active. Let it retry transient failures. After an outage, syncers should renew expired registrations and reconcile from current writer revisions, fetching a full STAR when operation history cannot bridge a gap.

Set `Config__PDS_SPACES_ENABLED=false` and restart to pause Spaces routes and notification delivery. The Host retains private records, keys, blobs, and the durable queue. Public sync and blob access continue to enforce private-data isolation. Keep using a Host version with those checks when serving any actor database that contains Spaces data.

The HTTP migration test uses two independently configured PDS hosts and a simulated PLC directory. For a separate reference SDK check, set `BLUENILE_TEST_STAR_CAPTURE_DIR` to an empty temporary directory and run the `SpaceMigrationEndpointTests` class. Copy `verify-migration.mjs` into a temporary Node project with `@atproto/space@0.1.0` installed and pass the captured `source.star`, `destination.star`, and `source-meta.star` files.

## Run the pinned PDS interoperability tests

Build [the reference checkout](https://github.com/bluesky-social/atproto/tree/675396f349891c9a153a0046d35c86ec7032bc82) in a Linux environment with its declared Node and pnpm versions. From its root, run the following commands.

```sh
PUPPETEER_SKIP_DOWNLOAD=true pnpm install --frozen-lockfile
pnpm run build:tooling
pnpm --filter @atproto/lex-client run prebuild
pnpm --filter @atproto/pds run prebuild
pnpm exec tsc --build packages/pds/tsconfig.build.json
pnpm --filter @atproto/oauth-provider-ui run build
```

Copy `test/Host.Tests/Interop/reference-pds.mjs` from Blue Nile to the root of that checkout and run `LOG_ENABLED=false node reference-pds.mjs`. This fixture uses disposable PDS data, a shared test PLC directory, and a loopback relay for signed requests. Use it only on a local test network.

With the fixture running, execute the following from the Blue Nile checkout in PowerShell.

```powershell
$env:BLUENILE_REFERENCE_PDS = 'http://127.0.0.1:38183'
$env:BLUENILE_REFERENCE_RELAY = 'http://127.0.0.1:38184'
dotnet test --project test/Host.Tests/Host.Tests.csproj --maximum-parallel-tests 4 --treenode-filter '/*/*/SpaceReferencePdsTests/*'
```

Omit the filter to run the full Host suite with the reference tests enabled. The reference tests exchange credentials and signed writer notifications in both directions, verify STAR, response MACs and paginated operation replay using the pinned SDK, check callback delivery and private blob access, and transfer authority metadata and repo data in both directions. Without the fixture URLs, the live tests are skipped.
