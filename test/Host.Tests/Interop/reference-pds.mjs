import { randomBytes } from 'node:crypto'
import { once } from 'node:events'
import { mkdtemp, rm } from 'node:fs/promises'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { PDS } from './packages/pds/dist/index.js'
import {
  COMMIT_MAC_PROFILE, RepoCommit, encapsulate, formatMacRequest, readRepoStar, verifyCommit, verifyRepoStarFull,
} from './packages/space/dist/index.js'

const pdsPort = Number(process.env.INTEROP_PDS_PORT ?? 38183)
const relayPort = Number(process.env.INTEROP_RELAY_PORT ?? 38184)
const root = await mkdtemp(join(tmpdir(), 'bluenile-reference-'))
const operations = new Map()
const notices = []
const callbacks = []
const encapsulations = new Map()
const pdsUrl = `http://localhost:${pdsPort}`
const relayUrl = `http://localhost:${relayPort}`
const bluePublicUrl = 'https://blue.interop.test'
const refPublicUrl = 'https://reference.interop.test'

function document(did, operation) {
  return {
    id: did,
    alsoKnownAs: operation.alsoKnownAs,
    verificationMethod: Object.entries(operation.verificationMethods).map(([id, key]) => ({
      id: `${did}#${id}`, controller: did, type: 'Multikey', publicKeyMultibase: key.slice(8),
    })),
    service: Object.entries(operation.services).map(([id, service]) => ({
      id: `${did}#${id}`, type: service.type,
      serviceEndpoint: service.endpoint === bluePublicUrl ? relayUrl
        : service.endpoint === pdsUrl ? refPublicUrl : service.endpoint,
    })),
  }
}

async function body(request) {
  const parts = []
  let length = 0
  for await (const part of request) {
    length += part.length
    if (length > 2 * 1024 * 1024) throw new Error('Fixture request too large')
    parts.push(part)
  }
  return Buffer.concat(parts).toString('utf8')
}

async function handler(request, response) {
  const path = new URL(request.url, relayUrl).pathname
  const json = (status, value) => {
    response.writeHead(status, { 'content-type': 'application/json' })
    response.end(JSON.stringify(value))
  }
  if (path === '/interop/notices') return json(200, notices)
  if (path === '/interop/callbacks') return json(200, callbacks)
  if (path === '/xrpc/com.atproto.space.confirmRegistration') {
    const { challenge } = JSON.parse(await body(request))
    return json(200, { challenge })
  }
  if (path === '/xrpc/com.atproto.space.notifySpaceUpdate') {
    callbacks.push(JSON.parse(await body(request)))
    return json(200, {})
  }
  if (path === '/xrpc/com.atproto.space.notifyRepoUpdate') {
    notices.push({ authorization: request.headers.authorization, body: await body(request) })
    return json(200, {})
  }
  if (path === '/interop/mac') {
    const { repo } = JSON.parse(await body(request))
    const key = operations.get(repo)?.verificationMethods.atproto_kem
    if (!key) return json(400, { error: 'No published KEM key' })
    const entry = await encapsulate(key)
    encapsulations.set(entry.keyShare, entry)
    return json(200, { keyShare: entry.keyShare, acceptSignature: formatMacRequest(COMMIT_MAC_PROFILE, entry.keyShare) })
  }
  if (path === '/interop/verify') {
    const { keyShare, snapshot, headers, repo, space } = JSON.parse(await body(request))
    const entry = encapsulations.get(keyShare)
    if (!entry) return json(400, { error: 'Unknown encapsulation' })
    encapsulations.delete(keyShare)
    const { commit, records } = await verifyRepoStarFull([Buffer.from(snapshot, 'base64')],
      { ...entry, headers: new Headers(headers), repo, space })
    return json(200, { keys: records.map(record => record.rkey), digest: Buffer.from(commit.data).toString('base64') })
  }
  if (path === '/interop/ops') {
    const { snapshot, pages, repo, space } = JSON.parse(await body(request))
    const initial = await readRepoStar([Buffer.from(snapshot, 'base64')])
    const startingRecords = []
    for await (const record of initial.records) startingRecords.push(record)
    const state = RepoCommit.fromRecords(startingRecords)
    let latest
    for (const { page, keyShare, headers } of pages) {
      const entry = encapsulations.get(keyShare)
      if (!entry) return json(400, { error: 'Unknown encapsulation' })
      encapsulations.delete(keyShare)
      latest = { ...page.commit, data: Buffer.from(page.commit.data.$bytes, 'base64') }
      verifyCommit(latest, { ...entry, headers: new Headers(headers), repo, space })
      state.applyOps(page.ops)
    }
    if (!latest || !state.matches(latest)) return json(409, { error: 'Repo digest mismatch' })
    return json(200, {})
  }
  const did = decodeURIComponent(path.slice(1))
  if (!did.startsWith('did:plc:')) return json(404, {})
  if (request.method === 'POST') {
    operations.set(did, JSON.parse(await body(request)))
    return json(200, {})
  }
  const operation = operations.get(did)
  return operation ? json(200, document(did, operation)) : json(404, { message: 'DID not found' })
}

const relay = createServer((request, response) => {
  handler(request, response).catch(error => {
    response.writeHead(400, { 'content-type': 'application/json' })
    response.end(JSON.stringify({ error: 'FixtureError', message: error.message }))
  })
})
relay.listen(relayPort, '127.0.0.1')
await once(relay, 'listening')
try {
  await using pds = await PDS.fromEnv({
    hostname: 'localhost', port: pdsPort,
    serviceDid: 'did:web:reference.interop.test',
    serviceHandleDomains: ['.test'],
    didPlcUrl: relayUrl,
    dataDirectory: root, blobstoreDiskLocation: join(root, 'blobs'),
    jwtSecret: randomBytes(32).toString('hex'), dpopSecret: randomBytes(32).toString('hex'),
    adminPassword: randomBytes(32).toString('hex'),
    plcRotationKeyK256PrivateKeyHex: '1'.padStart(64, '0'),
    devMode: true, disableSsrfProtection: true, inviteRequired: false, acceptingImports: true,
  })
  await pds.start()
  process.stdout.write(`Reference PDS ready at ${pdsUrl}; fixture at ${relayUrl}\n`)
  await Promise.race([once(process, 'SIGINT'), once(process, 'SIGTERM')])
} finally {
  relay.closeAllConnections()
  await new Promise(resolve => relay.close(resolve))
  await rm(root, { recursive: true })
}
