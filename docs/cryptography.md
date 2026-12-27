# Cryptography: where the public-key algorithms are, and which of them we can move

You do not need this document to run Homespool. Read it if you are deciding whether a deployment is
exposed by a weakness in some algorithm, or about to change a key type, a curve or a cipher list
and want to know what else depends on it.

It was written in **December 2026**, when 256-bit elliptic curves stopped being a safe default, and
it is an inventory first. The reasoning for each choice lives beside the code; this page is the one
place that lists them all.

## What happened, as far as anyone outside knows

- **A joint statement from OpenAI and Anthropic**, on 5 December, said researchers at each had
  separately found weaknesses in "some of the cryptography that protects the internet" while
  testing unreleased models. The weaknesses are "in the underlying mathematics and have always
  existed". It names no algorithm. **The only thing it vouches for is NIST's post-quantum
  standards**, which "rely on different math principles that do not share the same weaknesses",
  and it says there is no immediate threat to the public. Both companies moved their own
  migration to post-quantum from several years out to the first half of 2027.
- **The NSA's advisory** of 2 December, which the statement says refers to these discoveries, is
  reported to keep P-384 and P-521 among curves and no smaller one, and to accept RSA 3072 or P-384
  for classical roots of trust. That omission is where "256-bit curves are weakened" comes from:
  P-256, secp256k1 and the Curve25519 family alike.
- **So the weakness is mathematical, not a quantum computer**, and that much is in the statement
  itself. That it is confined to 256-bit curves is an inference from the advisory. Nothing public
  says RSA 3072 or P-384 is affected - and nothing says they are safe either. They are what the
  advisory is reported to tolerate on the way to post-quantum, not a destination.
- **Browsers and OpenSSH are moving anyway.** Chrome stops trusting P-256 certificate authority
  keys in March 2027, Mozilla has said Firefox will rank P-384 above both X25519 and P-256, and
  OpenSSH's development tree has `ssh-keygen` making ECDSA P-384 keys by default.

**No break has been published or demonstrated.** The statement is quoted from its own text; the
advisory and everything after it in the list above is press coverage, not the primary documents.
Everything below is positioning against findings whose details are deliberately not public, and
should be re-read when they are.

## Two kinds of exposure

They age differently, and that decides what is urgent.

- **Key agreement can be broken afterwards.** Someone who records a handshake today can attack it
  whenever the mathematics allows, and what falls out is the traffic it protected. This is the
  exposure worth being early about.
- **A signature has to be forged at the time.** Breaking a signing key lets an attacker
  impersonate its holder from then on, but nothing recorded earlier is harmed, and replacing the key
  ends it.

## The inventory

### What we could move, and did

| Where | Was | Is now |
|---|---|---|
| Key agreement on every people-facing TLS listener (`nginx/homespool-http.conf`) | `X25519MLKEM768`, then X25519, P-256, P-384 | `X25519MLKEM768`, then P-384, then X448, in our order |
| Key agreement on the connections the application opens itself: mail servers, push services, identity providers and Prusa (`Homespool.Host/openssl-groups.cnf`) | X25519, P-256, then larger curves | `X25519MLKEM768`, then P-384, X448 and P-521, with X25519 and P-256 last |
| The SSH key the Pi image's documentation tells people to make | ed25519 | ECDSA P-384 |
| Key agreement for live camera view (`go2rtc/patches/0006`) | X25519 | P-384 |
| The camera sidecar's certificate for live view (the same patch) | ECDSA P-256 | ECDSA P-384 |
| The algorithms a new passkey may be made with (`IdentityConfiguration.ConfigurePasskeys`, `passkeys.js`) | The nine the framework can verify, P-256 first | P-521, P-384, RSA under SHA-384, RSA under SHA-256, then P-256, and no others |

The hybrid group stays although half of it is X25519: a hybrid holds for as long as either half
does, and ML-KEM is not implicated. A client that offers none of the hybrid, P-384 and X448 can no
longer connect. TLS 1.2 clients have no hybrid and land on one of the other two; PrusaSlicer on macOS,
which is one, has P-384.

X448 is beside P-384 as its equal, not its fallback. It is not a 256-bit curve, and that the advisory
is not reported to name it says little, since the NSA's list never had it. Few servers or clients have
it. The ones that do are mostly OpenSSL, whose versions before 3.5 have no hybrid and rank X448 above
P-384. nginx takes P-384 from those all the same, because it goes by its own order: that is set for the
cipher, ChaCha20-Poly1305 first for the sake of a CPU without AES instructions, and covers the curve too.
It also means a client that offers the hybrid gets it, wherever in its list it stands.

On the application's own connections the 256-bit curves stay, as a last resort, because there the other
end is a server somebody else runs. One that has nothing larger would refuse the connection, and so
would a TLS 1.2 server whose certificate is on P-256. The order is a preference and the server has the
last word: most TLS 1.3 servers that would rather have X25519 still take the P-384 key share they are
sent, but one that insists on its own order can pick a 256-bit curve, and so can a TLS 1.2 server,
where there is no key share to take. The order is OpenSSL's configuration in the container image, so
the application run outside it uses its host's defaults.

A new passkey is made with the first algorithm on the page's list that the authenticator can do.
What that changes, and what it does not:

- **The list is ES512, ES384, PS384, RS384, RS256, ES256**, in that order. A security key that has
  P-521 or P-384 now uses it. An authenticator with RSA and no larger curve now makes an RSA key
  where it used to make a P-256 one.
- **RS256 is there for Windows Hello**, whose RSA is reported to be RS256 and nothing else, and
  which on older versions of Windows has no elliptic curve to fall back on. Ahead of ES256, it
  should also move a Windows Hello that has both from P-256 to RSA, most likely of 2048 bits.
- **Most passkeys still land on P-256.** A phone's own authenticator, a Mac's, and the password
  managers that sync have little else, which is why P-256 stays on the list at all.
- **The key is checked, not only the algorithm it names** (`PasskeyPublicKey`). ES384 and ES512 name
  a hash and not a curve, and the framework registers a P-256 key under either name; here each has to
  be on its own curve. The RSA algorithms name a hash and not a length, which the authenticator
  chooses, and the framework takes any; here it has to be 2048 bits or more. Not 3072, as for the
  certificates below: 2048 is common, and because RSA is asked for before P-256, an authenticator
  refused for its length would never get as far as P-256.
- **The log says which key each new passkey has**, in the line that says it was added: `ES384 on
  P-384`, `RS256 with RSA 2048`.
- **The list is the server's rule, and the order is the page's.** The server offers those six
  and refuses to register a credential on anything else (`IsAllowedAlgorithm`, in
  `IdentityConfiguration.ConfigurePasskeys`). The framework sends them in an order of its own,
  P-256 first, and has no option that moves an entry, so `passkeys.js` puts them in order before
  the browser sees them.
- **The rule is about making a passkey, not using one.** The framework consults it at
  registration and not at sign-in, so a passkey on an algorithm that is later dropped keeps
  working. A test holds that in place, because narrowing the list rests on it.
- **Passkeys made before this are untouched.** Each stays on the algorithm it was made with
  until its owner removes it and adds a new one.
- **Tested with stand-ins, not hardware.** Chromium against a stand-in authenticator shows the
  order the page asks in, and the server's tests register and sign in with a credential on each of
  the six. No real authenticator has registered an ES512, ES384 or RSA credential against this
  server yet.

Live view is WebRTC, whose media keys come from a DTLS 1.2 handshake between the browser and the
go2rtc sidecar. Three things about it are not obvious, and the patch's message has the detail:

- **go2rtc takes the server's side of that handshake, where it used to take the client's.** In
  DTLS 1.2 the client's curve list also says which curves a certificate may be on, so a client
  offering P-384 alone is refused by a browser whose own certificate is P-256. Only the server
  gets to choose.
- **It needs pion/dtls 3.1.11 or later**, which go2rtc 1.11.0 pins (3.1.16); the 3.0.10 that
  1.9.14 pinned ignores the server's list. The patch's own test fails the build on an older one.
- **It was tested against Chromium 158**, on 1.9.14 with pion/dtls taken newer and again on
  1.10.0 as released, with the handshake read off the wire: P-384 agreed, a P-384 certificate
  accepted, video playing. Unpatched 1.10.0 agrees X25519 and presents P-256 to the same browser.
  As the server, go2rtc also picks the SRTP profile, and Chromium then lands on AEAD_AES_256_GCM
  rather than AES128_CM_HMAC_SHA1_80. On 1.11.0 live view was played in Chromium 156, with
  go2rtc on the server's side and the same SRTP profile; that the curve is P-384 there rests on
  the patch's own test, not on a capture. **Firefox and Safari have not been tried.** A browser
  that will not agree P-384 gets no live view and keeps the still picture, which is the fallback
  for every other failure too.

There is no post-quantum option here yet. Chromium offers `X25519MLKEM768` in this handshake, and
pion/dtls takes it up from version 4, over DTLS 1.3 only. go2rtc 1.11.0 is on version 3, and gets to
version 4 by moving to pion/webrtc 5, which is still a release candidate. Once it has, that group
belongs in front of P-384, as on the TLS listeners.

### What stays on a 256-bit curve, because the other end decides

| Where | Algorithm | Kind | Why it cannot move |
|---|---|---|---|
| Printer TLS, port 15443 (`nginx/homespool-printer.conf`) | ECDHE on P-256 | Key agreement | Buddy firmware offers one curve, and one ciphersuite: `ECDHE-ECDSA-AES128-GCM-SHA256` before 9.0.0, `ECDHE-ECDSA-CHACHA20-POLY1305` from 9.0.0 on. The listener also accepts X25519, X448, P-384 and P-521, and TLS 1.3, as Prusa Connect does; no printer offers them yet. |
| The printer certificate authority and its leaf (`PrinterCertificateAuthority.cs`) | ECDSA P-256 | Signature | Both ciphersuites are ECDSA and P-256 is the only curve: an RSA or P-384 certificate shares nothing with the firmware. |
| Passkeys, for most people (`IdentityConfiguration.ConfigurePasskeys`) | ECDSA P-256 | Signature | The authenticator chooses from the list it is given, and most platform authenticators can do little but P-256. Larger curves and RSA are asked for first, as above; refusing P-256 outright would refuse most people's passkeys. |
| Web push, server identity (`VapidKeyStore.cs`) | ECDSA P-256 | Signature | RFC 8292 fixes the curve. |
| Web push, payload encryption (`WebPushSubscriptionKeys.cs`) | ECDH on P-256 | Key agreement | RFC 8291 fixes the curve, and the browser makes the other key. |
| Firmware image verification (`PrusaFirmwareVerifier.cs`) | ECDSA secp256k1 | Signature, verified only | The key is Prusa's. |
| Live camera view, the browser's certificate | ECDSA P-256 | Signature | The browser makes it, and WebRTC lets a page ask only for P-256 or RSA. Nothing verifies it beyond the fingerprint the browser itself sent over HTTPS. |

What each of those would cost if the reports are right:

- **The printer link** is the largest, and it is the one this project exists to be compatible
  with. A recorded session yields the printer's token, the commands sent to it and what it
  reports about itself; a forged certificate lets something else stand in for Homespool to the printer.
  Its reach is whoever can see traffic between the printer and the proxy, which is the local
  network for most deployments and the internet for one that publishes 15443.
- **Passkeys** are sign-in credentials. Forging one takes the public key, which lives in the
  database and is never sent to the browser at sign-in, so the attacker this helps is one who
  already has the database.
- **Web push** carries notification text. The payload encryption is what keeps that text from the
  push service itself, since the connection to the push service is already TLS. A forged server
  identity would let someone who also knows a subscription's endpoint address send to it.
- **Firmware verification** would accept an image signed by someone who had recovered Prusa's
  key. That is Prusa's exposure before it is ours.

### What is not on a curve at all

| Where | Algorithm |
|---|---|
| People-facing certificates, self-signed and ACME alike | RSA 3072 |
| The key that encrypts the data-protection key ring (`DataProtectionCertificate.cs`) | RSA 3072 |
| The encrypted private keys on the certificates volume | AES-256 under PBKDF2-SHA256 |
| Passwords, recovery codes, API tokens, sign-in cookies | Hashes and symmetric keys |
| Authenticator-app codes | HMAC-SHA1, as RFC 6238 specifies |

RSA is why the people-facing certificates needed no change. That rests on the advisory as
reported, not on the statement, which vouches for nothing classical: RSA 3072 is where these keys
can stay for now, and the first thing to revisit when the details are published or when a
post-quantum signature is something browsers and the framework accept.

### What belongs to someone else's defaults

- **The optional direct HTTPS listener** (`Listeners:UserHttpsPort`) is Kestrel with no cipher policy
  of ours, so it takes whatever .NET and OpenSSL offer. Its key agreement follows the order the
  application's own connections use, 256-bit curves last, since both read the same configuration. The
  shipped `compose.yaml` does not set it; nginx is in front.
- **Outbound TLS** has its key agreement ordered, as above. The versions and ciphers are the runtime's
  defaults, and the certificate, often on P-256, is the other end's.
- **Sign-in through an external identity provider** trusts tokens signed with the provider's
  choice of algorithm.
- **SSH on the Pi image** is Debian's sshd, unconfigured. Its host keys and key exchange are
  Debian's defaults and move with Debian's updates. The login file accepts any key type sshd does,
  so an existing ed25519 key keeps working; only the advice changed.

## What would change this page

- **Firmware that offers a second curve or key exchange.** Then the printer listener and the
  authority can move, and that is the change that matters most here.
- **A post-quantum or larger-curve algorithm that platform passkeys actually offer.** Then it
  goes at the front of the list, and once people have moved, P-256 comes off it. Passkeys already
  made on P-256 would still sign in after that; ending them is a separate step.
- **A revision of the Web Push RFCs**, shipped in browsers.
- **Published details of the weakness.** If it reaches P-384 or RSA, everything in the first
  table but the hybrid group is exposed again, and the answer is post-quantum throughout: a second
  hybrid group for the TLS fallback, and new certificates. If it is narrower than reported,
  nothing here needs undoing.
