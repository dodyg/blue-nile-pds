# Spaces compatibility vectors

`reference.json` was emitted by `generate.mjs` using published reference packages. The route lexicons are pinned separately to upstream commit `675396f349891c9a153a0046d35c86ec7032bc82`.

To regenerate, copy the script into a temporary Node project, install the packages below, and redirect its output to `reference.json`. Node 26.8.2 was used. The test keys are fixed public vectors, and the generator fixes time and randomness. Interpret JWT time checks relative to the fixture's `iat`.

```sh
npm install --save-exact @atproto/space@0.1.0 @atproto/crypto@0.5.9 @atproto/lex-cbor@0.1.11 @atproto/lex-data@0.1.11 @atproto/syntax@0.8.0
node generate.mjs > reference.json
```

The vector includes both URI forms, canonical record bytes and CID, LtHash digest, commit JSON and CBOR, a STAR archive, three JWTs, a signed credential request, an HPKE shared secret, and commit and record MAC headers. The .NET tests exercise the URI and commit serialization in this package. Later packages should consume the credential and archive vectors as their implementations land.
