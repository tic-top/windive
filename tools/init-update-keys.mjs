import { generateKeyPairSync } from 'node:crypto'
import { mkdirSync, readdirSync, realpathSync, writeFileSync } from 'node:fs'
import { homedir } from 'node:os'
import { join, sep } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = realpathSync(fileURLToPath(new URL('..', import.meta.url)))
const directory = process.env.WINDIVE_KEYS_DIR || join(homedir(), '.config/windive/signing')
mkdirSync(directory, { recursive: true, mode: 0o700 })
if ((realpathSync(directory) + sep).startsWith(root + sep)) throw new Error('Keep signing keys outside the checkout')
if (readdirSync(directory).length) throw new Error('Signing directory is not empty. Reuse existing keys or choose a new directory for a new distribution.')

const mac = generateKeyPairSync('ed25519')
const windows = generateKeyPairSync('ec', { namedCurve: 'prime256v1' })
const seed = mac.privateKey.export({ format: 'jwk' })
const privateOptions = { mode: 0o600, flag: 'wx' }
writeFileSync(join(directory, 'macos.key'), Buffer.from(seed.d, 'base64url').toString('base64'), privateOptions)
writeFileSync(join(directory, 'windows.key'), windows.privateKey.export({ type: 'pkcs8', format: 'pem' }), privateOptions)
writeFileSync(join(directory, 'macos-public.txt'), Buffer.from(seed.x, 'base64url').toString('base64') + '\n', { flag: 'wx' })
writeFileSync(join(directory, 'windows-public.pem'), windows.publicKey.export({ type: 'spki', format: 'pem' }), { flag: 'wx' })
console.log('Back up the signing directory securely. Only copy macos-public.txt and windows-public.pem into updates/.')
