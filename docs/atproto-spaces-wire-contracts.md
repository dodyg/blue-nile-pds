# AT Protocol Spaces wire contracts

Review against reference commit `675396f349891c9a153a0046d35c86ec7032bc82`. The lexicons in `src/Core/CommonWeb/lexicons/com/atproto` define parameter constraints, media types, and method-specific errors. The reference handlers determine which credentials are accepted and when account status is checked. [Implementation plan](atproto-spaces-implementation-plan.md) · [Reference handlers](https://github.com/bluesky-social/atproto/tree/675396f349891c9a153a0046d35c86ec7032bc82/packages/pds/src/api/com/atproto)

## Route and authorization matrix

Names in this table are relative to `com.atproto.space` unless fully qualified. JSON means `application/json` and STAR means `application/vnd.dasl.star`. Limits and XRPC error names are in the matching checked-in lexicon. For routes that read a specific repo, enforce that repo's availability and apply only the recovery exceptions in the reference handler.

| Method | Recipient | Authorization or grant | Body → response | Package |
| --- | --- | --- | --- | --- |
| createSpace | Authority PDS | Account, manage=create | JSON → JSON | 4 |
| getSpace | Authority PDS | Authority account with read_self | — → JSON | 4 |
| updateSpace, deleteSpace, removeWriter | Authority PDS | Authority account with manage=update for updateSpace and removeWriter, manage=delete for deleteSpace | JSON → — | 4 |
| listSpaces | Account PDS | Account with read_self covering the requested filters | — → JSON | 4 |
| com.atproto.memberspace.listMembers | Authority PDS | Authority account with read_self | — → JSON | 4 |
| com.atproto.memberspace.putMembers, com.atproto.memberspace.removeMembers | Authority PDS | Authority account with manage=update | JSON → — | 4 |
| getDelegationToken | Member PDS | Account with whole-space read | — → JSON | 4 |
| authorizeSpaceSync | Active authority PDS | Policy-admitted delegation and/or client attestation as applicable, P-256 holder key | JSON → JSON | 4, 6 |
| createRecord, putRecord, deleteRecord, applyWrites, clearRecords | Writer PDS | Repo owner with the applicable per-operation write grants | JSON → JSON | 5 |
| getLatestCommit, getRecord, listRepoOps | Writer PDS | Repo owner with read_self or space credential with holder proof and response MAC | — → JSON | 5 |
| getRepo | Writer PDS | Repo owner with read_self or space credential with holder proof and response MAC | — → STAR | 5 |
| listRecords, listBlobs | Writer PDS | Repo owner with read_self or space credential with holder proof | — → JSON | 5 |
| getBlob | Writer PDS | Repo owner with read_self or space credential with holder proof | — → blob media type | 5 |
| listWriters | Active authority PDS | Space credential with holder proof | — → JSON | 6 |
| notifyRepoUpdate | Authority PDS | Writer service JWT bound to authority and method | JSON → — | 6 |
| notifyCredentialsRevoked | Writer PDS | Authority service JWT bound to local repo and method | JSON → — | 6 |
| confirmRegistration | External syncer | Registration token and challenge echo | JSON → JSON | 6 |
| notifySpaceUpdate | External syncer | Registration token scoped to space | JSON → — | 6 |
| com.atproto.managedspace.checkAccess | External managing app | Authority service JWT bound to service and method | — → JSON | 4 |
| com.atproto.server.reserveKemKey | Destination PDS | Account creation or migration reservation flow | JSON → JSON | 3 |
| exportSpaceMeta | Authority PDS | Authority account with read_self, subject to the reference recovery rules | — → STAR | 7 |
| importSpaceMeta, importRepo | Destination PDS | Authenticated migrating account, matching archive and applicable management or repo permissions | STAR → — | 7 |

## Serialization notes

- Pass space references and record URIs through `SpaceReference` and `SpaceRecordUri` at the boundary. Generated `space-ref` properties are strings. Generated `at-uri` fields can carry the raw value, while the public `ATUri` component accessors belong to the public URI grammar.
- Use `SpaceWireJson.Options` for generated Spaces JSON models. It writes Lexicon bytes as a `$bytes` object. Use its raw policy envelopes for create/update requests and get responses so a future policy discriminator survives decoding. Validate the raw policy and select the supported policy model in package 4. The published policy record requires the same open-union treatment when package 4 builds or reads such a record.
- Use binary streaming for STAR request and response bodies. Use the existing CanonicalDagCbor encoder for deterministic writes. The generated CBOR reader accepts the reference commit, while the generated writer orders fields differently. The checked-in STAR fixture is a repo snapshot with a single canonical record. Archive processing and real credential verification are assigned to later packages.
- Space declarations and permission sets are Lexicon documents. SpaceTypeDeclaration reads the resolved declaration and checks the NSID and default collections. Network resolution and grant evaluation belong with OAuth in package 3.
