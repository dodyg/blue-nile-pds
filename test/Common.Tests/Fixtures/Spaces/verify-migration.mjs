import { createReadStream } from 'node:fs'
import assert from 'node:assert/strict'
import { readRepoStar, readSpaceMetaStar } from '@atproto/space'

const [source, destination, metadata] = process.argv.slice(2)
if (!source || !destination || !metadata) {
  throw new Error('Usage: node verify-migration.mjs source.star destination.star source-meta.star')
}

async function snapshot(path) {
  await using archive = await readRepoStar(createReadStream(path))
  const records = []
  for await (const record of archive.records) {
    records.push([record.collection, record.rkey, record.cid.toString()])
  }
  return { commit: archive.commit, records }
}

const before = await snapshot(source)
const after = await snapshot(destination)
const authority = await readSpaceMetaStar(createReadStream(metadata))
assert.equal(authority.space, before.commit.space)
assert.equal(after.commit.space, before.commit.space)
assert.equal(after.commit.repo, before.commit.repo)
assert.deepEqual(after.commit.data, before.commit.data)
assert.deepEqual(after.records, before.records)
assert.equal(authority.policy.$type, 'com.atproto.memberspace.policy')
assert.equal(authority.policyState.length, 1)
console.log('The reference SDK accepted both migrated repo snapshots and the authority archive.')
