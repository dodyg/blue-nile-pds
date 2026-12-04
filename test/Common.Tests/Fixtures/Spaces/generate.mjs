import { P256Keypair } from '@atproto/crypto'
import { encode } from '@atproto/lex-cbor'
import {
  COMMIT_MAC_PROFILE,
  RECORD_MAC_PROFILE,
  createClientAttestation,
  createCommitMacHeaders,
  createDelegationToken,
  createRecordMacHeaders,
  createSpaceCredential,
  createSpaceSigHeaders,
  decapsulate,
  formatMacRequest,
  parseMacRequest,
  RepoCommit,
  serializeRecord,
  spaceHostAud,
  writeRepoStar,
  writeSpaceMetaStar,
} from '@atproto/space'

const authority = 'did:example:space'
const repo = 'did:web:writer.example'
const space = `at:space/${authority}/com.example.forum/general`
const collection = 'com.example.forum.post'
const rkey = 'welcome'
const uri = `${space}/${repo}/${collection}/${rkey}`
const rev = '3kbcq3p7ad422'
const sample = { $type: collection, text: 'Hello Spaces' }
const record = await serializeRecord(collection, rkey, sample)
const repoCommit = new RepoCommit().add(collection, rkey, record.cid)
const commit = repoCommit.toCommit({ space, repo, rev })
const archive = []
for await (const bytes of writeRepoStar(commit, [record])) archive.push(bytes)
const meta = []
for await (const bytes of writeSpaceMetaStar({
  space,
  policy: {
    $type: 'com.atproto.memberspace.policy', publicRead: false, publicWrite: false,
    publishPolicy: true, publishMembers: true,
  },
  policyState: [{
    key: `com.atproto.memberspace.member/${repo}`,
    value: { $type: 'com.atproto.memberspace.member', read: true, write: false },
  }],
  writers: [{ did: repo, repoRev: rev, spaceRev: rev, data: commit.data }],
})) meta.push(bytes)

// Public test keys only. Freeze the clock and randomness for fixture generation.
const testKey = (value) => P256Keypair.import(value.toString(16).padStart(64, '0'))
const [issuer, holder, kem, ephemeral] = await Promise.all([1, 2, 3, 4].map(testKey))
Date.now = () => 1796169600000
let randomByte = 0
globalThis.crypto.getRandomValues = (bytes) => bytes.fill(++randomByte)
const aud = spaceHostAud(authority)
const delegationToken = await createDelegationToken({ iss: repo, sub: space, aud, keypair: issuer })
const credential = await createSpaceCredential({ iss: authority, sub: space, keyId: holder.did(), keypair: issuer })
const attestation = await createClientAttestation({
  clientId: 'https://app.example/client.json', aud, kid: 'test', keypair: issuer,
})
const { headers: requestHeaders } = await createSpaceSigHeaders({
  authorization: `Atproto-Space-Credential ${credential}`, audience: repo, keypair: holder,
})
const sharedSecret = decapsulate(kem, ephemeral.did())
function mac(profile, responseHeaders) {
  const acceptSignature = formatMacRequest(profile, ephemeral.did())
  return { acceptSignature, responseHeaders: responseHeaders({
    ...parseMacRequest(acceptSignature, profile), sharedSecret,
  }).headers }
}
const b64 = (value) => Buffer.from(value).toString('base64')
console.log(JSON.stringify({
  space, uri, authority, repo, collection, rkey, rev, sample,
  cid: record.cid.toString(), recordCbor: b64(record.bytes),
  digestHex: Buffer.from(commit.data).toString('hex'),
  commit: { ...commit, data: { $bytes: b64(commit.data).replace(/=+$/, '') } },
  commitCbor: b64(encode(commit)),
  repoStar: b64(Buffer.concat(archive)),
  metaStar: b64(Buffer.concat(meta)),
  iat: Date.now() / 1000, issuerKey: issuer.did(), holderKey: holder.did(), kemKey: kem.did(),
  delegationToken, credential, attestation, requestHeaders,
  sharedSecret: b64(sharedSecret),
  commitMac: mac(COMMIT_MAC_PROFILE, (params) => createCommitMacHeaders(commit, params)),
  recordMac: mac(RECORD_MAC_PROFILE, (params) => createRecordMacHeaders(uri, record.cid, params)),
}, null, 2))
