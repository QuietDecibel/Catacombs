# Cryptographic Security Testing Handbook

A practical reference for finding, exploiting (in a lab), and fixing cryptographic
weaknesses in **systems you own or are explicitly authorized to test**. The goal is
defensive: understand how a real attacker would approach your product's crypto so you
can close the gaps before they do.

---

## 0. Scope and rules of engagement

Before any testing, write this down and keep it with the engagement:

- **Authorization.** Only test assets you own or have written permission to test. Keep
  the authorization (scope, dates, signoff) on file. For third-party components (cloud
  KMS, payment processors, SaaS), check their pentest policy first — many require
  advance notice.
- **Scope boundaries.** List in-scope hosts/apps/APIs and explicitly out-of-scope ones.
  Crypto testing can touch shared infrastructure; know where your authorization stops.
- **Data handling.** Use synthetic or de-identified data where possible. If you must
  touch real secrets/keys in a test, treat the test environment as production-sensitive.
- **Non-destructive by default.** Prefer read/observe over modify. Get explicit signoff
  before anything that could corrupt data, exhaust keys, or trigger lockouts.
- **Disclosure.** Decide up front how findings are recorded and who gets them.

A finding without a reproduction and a remediation is only half done. Every item below
should end in: *what's wrong → how to confirm it → how to fix it*.

---

## 1. Threat model first

You can't test crypto well without knowing what you're defending against. For each
product, answer:

1. **What are you protecting?** (credentials, PII, payment data, session integrity,
   firmware authenticity, licensing…)
2. **Against whom?** (passive network observer, active MITM, malicious client, insider,
   someone who steals a database dump, someone who steals a backup/laptop…)
3. **What's the crypto actually doing?** (confidentiality, integrity, authentication,
   non-repudiation, freshness/anti-replay)
4. **Where do keys live and who can reach them?**

Map every place crypto is used: TLS termination, at-rest encryption, password storage,
API signing, JWTs/sessions, licensing, inter-service auth, backups, firmware signing.
Each is a test target.

---

## 2. Inventory: find all the crypto before testing it

You cannot test what you can't see. Build an inventory.

**In source / binaries:**
```bash
# Find crypto usage across a codebase
grep -rniE 'aes|des|rc4|md5|sha1|sha256|hmac|rsa|ecdsa|ecdh|pbkdf2|bcrypt|scrypt|argon2|random|secret|token|iv|nonce|cipher' --include='*.{py,js,ts,go,java,c,cpp,rb,php,cs}' .

# Hardcoded-secret smell test (follow up every hit by hand)
grep -rniE '(api[_-]?key|secret|password|private[_-]?key|BEGIN (RSA|EC|OPENSSH|PGP))' .
```
Consider dedicated tools: `gitleaks`/`trufflehog` (secrets in history), `semgrep` with
crypto rulesets, and SBOM tools to catch vulnerable crypto libraries.

**On the wire / in services:** enumerate every TLS endpoint, every API that signs or
verifies, every cookie/token issued.

**At rest:** database columns, disk/volume encryption, object storage, backups, logs
(secrets leaking into logs is extremely common).

Record for each: primitive, mode, key size, key source, where keys are stored, who can
read them.

---

## 3. The weakness catalog (what to look for, how to confirm, how to fix)

This is the core. Each class = a real attack path against your own product.

### 3.1 Weak or obsolete primitives
- **Look for:** MD5, SHA-1, DES/3DES, RC4, 1024-bit RSA, raw ECB mode, custom ciphers.
- **Confirm:** grep the inventory; check TLS cipher suites; check token/signature algos.
- **Fix:** AES-256-GCM or ChaCha20-Poly1305 for symmetric AEAD; RSA ≥3072 or ECC
  (P-256/Ed25519); SHA-256+ for hashing. Remove "roll-your-own" crypto entirely.

### 3.2 Bad modes and AEAD misuse
- **ECB mode** leaks structure (identical plaintext blocks → identical ciphertext). The
  classic "ECB penguin" demo. Confirm by encrypting a file of repeated blocks and
  checking for repetition in the ciphertext.
- **Unauthenticated encryption** (CBC/CTR without a MAC) → tampering and padding-oracle
  attacks. Prefer AEAD (GCM, Poly1305) so integrity is built in.
- **Fix:** always use authenticated encryption; never encrypt-then-ignore-integrity.

### 3.3 Nonce / IV problems
- **Look for:** static or counter-from-zero IVs, nonce reuse under the same key
  (catastrophic for GCM and CTR — reused GCM nonce can leak the auth key), predictable IVs
  for CBC (BEAST-style).
- **Confirm:** capture multiple ciphertexts; check whether IV/nonce repeats; inspect code
  for fixed IVs.
- **Fix:** random IVs from a CSPRNG per message, or a strict never-repeating counter tied
  to the key's lifetime. Rotate keys well before nonce space is exhausted.

### 3.4 Padding oracles and error-leak oracles
- **Look for:** CBC decryption that returns distinguishable errors for "bad padding" vs
  "bad MAC" vs "bad content"; different response times.
- **Confirm (lab only):** send modified ciphertexts and watch for distinguishable
  responses/timing. This is how Vaudenay-style padding-oracle and Lucky13 attacks work.
- **Fix:** AEAD; constant-time, indistinguishable error handling; MAC-then-check before
  touching plaintext.

### 3.5 Password storage
- **Look for:** plaintext, unsalted hashes, fast hashes (MD5/SHA-256 straight), shared
  salts.
- **Confirm:** inspect the user store; check the hashing routine.
- **Fix:** Argon2id (preferred), scrypt, or bcrypt with sane cost parameters; unique
  per-user salt; a server-side "pepper" in an HSM/secret store is a bonus. Tune cost to
  your hardware.

### 3.6 Randomness
- **Look for:** `rand()`, `Math.random()`, `random` (non-crypto), time-seeded PRNGs,
  predictable token/ID generation, weak session IDs.
- **Confirm:** collect many tokens and test for predictability/low entropy; check the
  source of randomness in code.
- **Fix:** OS CSPRNG (`/dev/urandom`, `getrandom`, `secrets` in Python,
  `crypto.randomBytes` in Node, `crypto/rand` in Go). Never seed crypto RNGs from time or PID.

### 3.7 Key management (usually the real weakness)
- **Look for:** keys in source/config/images/env dumps, keys in logs, no rotation, one
  key for everything, keys shipped to clients, keys never revocable.
- **Confirm:** search repos + build artifacts + container images + backups; review how
  keys are provisioned and rotated.
- **Fix:** keys in a dedicated KMS/HSM or secret manager; least-privilege access;
  rotation and revocation procedures; separate keys per purpose/environment; envelope
  encryption for data keys.

### 3.8 TLS / transport
- **Look for:** TLS < 1.2, weak cipher suites, no cert validation (or disabled in
  clients!), missing HSTS, mixed content, self-signed in prod, expired/short keys,
  renegotiation issues.
- **Confirm:** `testssl.sh`, `sslscan`, `nmap --script ssl-enum-ciphers -p 443 <host>`,
  Qualys SSL Labs for public endpoints.
- **Fix:** TLS 1.2+ (prefer 1.3), modern suites, strict cert validation everywhere
  including internal service-to-service and mobile clients, HSTS, OCSP stapling.

### 3.9 Tokens, JWTs, and sessions
- **Look for:** `alg: none`, algorithm-confusion (RS256↔HS256 using the public key as an
  HMAC secret), weak HMAC secrets, no expiry, no audience/issuer checks, tokens not
  invalidated on logout, sensitive data in unencrypted JWT payloads.
- **Confirm (lab):** craft tokens with modified `alg`/claims and see if they're accepted;
  brute-force weak HMAC secrets against captured tokens.
- **Fix:** pin the expected algorithm server-side; strong random secrets or proper
  asymmetric keys; validate exp/nbf/aud/iss; short lifetimes + refresh; server-side
  revocation where needed.

### 3.10 Signature and verification bugs
- **Look for:** signatures that are generated but never verified, verification that
  doesn't check the whole message, accepting unsigned fallback, missing anti-replay
  (no nonce/timestamp), ECDSA with reused/weak `k` (leaks the private key).
- **Fix:** verify on every trust boundary; sign the full canonical message; deterministic
  ECDSA (RFC 6979) or Ed25519; include and check freshness tokens.

### 3.11 Side channels
- **Look for:** non-constant-time comparisons of secrets/MACs/tokens, data-dependent
  branches in crypto code, cache-timing exposure in sensitive paths.
- **Confirm:** review comparison routines; measure response timing where feasible.
- **Fix:** constant-time compare (`hmac.compare_digest`, `crypto.timingSafeEqual`,
  `subtle.ConstantTimeCompare`); use vetted library primitives rather than hand-written.

---

## 4. A repeatable testing methodology

1. **Recon & inventory** (§2): list every crypto touchpoint.
2. **Threat-model each touchpoint** (§1): what breaks if this fails?
3. **Static review:** read the code/config against the catalog (§3). Automate with
   `semgrep`, crypto linters, secret scanners.
4. **Dynamic testing (lab):** capture real traffic and tokens; attempt the confirmations
   in §3 against a **non-production** copy with authorization.
5. **Prioritize:** rank by impact × exploitability. A reused GCM nonce or an `alg:none`
   acceptance is critical; a theoretical timing leak on a non-secret may be low.
6. **Remediate & re-test:** apply the fix, then re-run the exact reproduction to prove
   closure.
7. **Regression-guard:** turn each finding into an automated test / CI check so it can't
   silently return.

---

## 5. Tooling (defensive / authorized)

- **TLS:** `testssl.sh`, `sslscan`, `nmap` ssl scripts, SSL Labs.
- **Static / secrets:** `semgrep`, `gitleaks`, `trufflehog`, `bandit` (Python), compiler/
  linter crypto rules, SBOM + dependency CVE scanners (`osv-scanner`, `trivy`).
- **Token/JWT:** jwt libraries' own verify tooling; a scratch script to craft test tokens
  against your lab.
- **Fuzzing / oracles:** custom scripts in a lab; `mitmproxy` for inspecting/altering your
  own traffic; Burp/ZAP for app-layer crypto handling (authorized targets only).
- **Hashcat/John:** for auditing *your own* password-hash strength (confirm costs resist
  cracking). Only against hashes you're authorized to test.
- **Libraries to standardize on:** libsodium/NaCl, `cryptography` (Python), Tink, Go
  `crypto/*`. The best fix for most findings is "stop hand-rolling; use a vetted library
  correctly."

---

## 6. Learning path (to research these subjects properly)

- **Foundations:** *Serious Cryptography* (Aumasson); *Crypto 101* (free); *Real-World
  Cryptography* (Wong).
- **Attacks hands-on:** **CryptoPals challenges** — the single best way to learn how these
  attacks actually work, legally, on toy targets. Covers ECB detection, CBC padding
  oracles, nonce reuse, RSA bugs, timing, and more.
- **Standards & guidance:** NIST SP 800-57 (key management), SP 800-131A (algorithm
  transitions), OWASP ASVS (crypto verification requirements), OWASP Cryptographic Storage
  Cheat Sheet, RFCs for the protocols you use (TLS 1.3 = RFC 8446).
- **Practice safely:** CTFs (crypto category), deliberately-vulnerable apps you host
  yourself (OWASP Juice Shop, DVWA), and your own staging environments.
- **Post-quantum (forward-looking):** track NIST PQC (ML-KEM/Kyber, ML-DSA/Dilithium) and
  plan crypto-agility so primitives can be swapped later.

---

## 7. Reporting template

For each finding:

- **Title & severity** (impact × exploitability)
- **Location** (component, file/endpoint)
- **Description** — what the weakness is
- **Reproduction** — exact steps / script that confirmed it (lab)
- **Impact** — what an attacker gains
- **Remediation** — the concrete fix
- **Verification** — how closure was re-tested + the regression guard added

---

*Use this only against systems you own or are explicitly authorized to assess. Keep the
scope, authorization, and data-handling rules from §0 attached to every engagement.*
