# LibertyCore Protocol Specification

This document is the single source of truth for verified packet framing, opcodes, encryption/compression behavior, and handshake state transitions for **LibertyCore**.

## Reverse-Engineering Policy

Per `AGENTS.md`:
1. **Do not invent opcodes or fields:** Only opcodes and `.proto` messages verified from `captures/` may be registered here and implemented as handlers. Unknown fields must be marked `// TODO: Unverified wire field`.
2. **Keep this document in sync:** Every newly decoded capture and `.proto` update in `schemas/` must update the tables and state diagram below immediately.
3. **Log unknown packets:** Incoming opcodes without a registered handler are logged by `LibertyCore.Gateway` (opcode ID, payload length, and hex dump) without terminating the connection unless framing itself is malformed.

---

## Discovered Network Endpoints (`captures/dns_lookup.pcapng`, `captures/loopback.pcapng`)

> [!NOTE]
> Extracted from `captures/dns_lookup.pcapng` (456 IPv4 UDP/53 DNS packets) and `captures/loopback.pcapng` (11,558 physical NIC Ethernet frames on `192.168.1.137`).
> `captures/loopback.pcapng` contains **0** `127.0.0.1` loopback packets because `netsh trace` / `etl2pcapng` recorded physical Wi-Fi NIC NDIS frames while the 4 redirected NCSoft domains were already pointed to `127.0.0.1`. Use `LibertyCore.PacketLogger` on `127.0.0.1:443` (or Npcap loopback / Frida-MinHook) to capture redirected loopback traffic.

### NCSoft / Throne and Liberty Endpoints

| Observed Order | Hostname | Port | CNAME Target | Resolved IP(s) | Verified Role / Payload Status | Redirected (`launcher.json`) |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| `+94.7s` | `lagavulin.ncsoft.com` | `443` (verified TLS 1.3 + HTTP/1.1) | `d3ar7iwt4szeu7.cloudfront.net` | `3.175.115.50`, `3.175.115.51`, `3.175.115.79`, `3.175.115.95` | Initial bootstrap CDN: verified `GET /win/{appGuid}/{def,pef}.ec{.key}` (binary response schema `TBD`) | Yes (`127.0.0.1`) |
| `+110.5s` | `mobileappconfig.g.nc.com` | `443` (verified TLS 1.3 + HTTP/1.1) | `mobileappconfig-seoul.g.nc.com` | `216.107.253.9` | Client config service: verified `GET /MobileAppConfigSdk/app/{key,policy}` and `POST /MobileAppConfigSdk/app/policy/maintenance` (`NCMop/3.32.0`, `Authorization: JWT`); cached offline under `captures/assets/mobileappconfig/` | Yes (`127.0.0.1`) |
| `+111.6s` | `api.g.nc.com` | `443` (verified TLS 1.3 + HTTP/1.1) | — | `3.106.96.253`, `13.237.175.146` (AWS) | Platform API: verified `PUT /deviceinfo/...`, `GET /geolocations/v1.0/me`, `POST /sessions/v1.0/{login_sessions;token,sessions,authn_token}`, `GET /account/v1.0/me/{user_credentials,Country}`, `GET/PUT /storage/v1.0/buckets/{bucket}/objects/{key}`, `GET /mpay/v1.0/payments/rebilling/count`, and `GET /conti-view/v1.0/contents/{gameCode}/{contentKey}` | Yes (`127.0.0.1`) |     
| `+114.3s` | `kilchoman.ncsoft.com` | `443` (verified TLS 1.3 + HTTP/1.1) | `dk7noxdv456fq.cloudfront.net` | `3.175.115.39`, `3.175.115.93`, `3.175.115.126`, `3.175.115.127` | AWS Kinesis Firehose telemetry: verified `POST /` (`X-Amz-Target: Firehose_20150804.PutRecord`, `application/octet-stream`) | Yes (`127.0.0.1`) |
| `+157.6s` | `tlcrash.gg.nc.com` | `443` (verified TLS 1.3 + HTTP/1.1) | — | `216.107.244.204` | Crash reporter / telemetry: verified `POST /api/3/envelope/` (`sentry.native.unreal/0.14.1`, `application/x-sentry-envelope`) | Yes (`127.0.0.1`) |
| Post-`authn_token` | `193.203.4.8` (direct IP) | `10000` (verified TCP `FTcpConnection`) | — | `193.203.4.8` | Gate / Account TCP server (verified bidirectional 8-byte LE framing `TotalFrameLength ^ 0xB06C4A01` + `uint32 wireOpcode` where `internalOpcode = (uint16)(wireOpcode ^ 0x12345678)` + `proto3` across **14 opcodes** from `captures/tcp_10000.pcapng`; implemented in `LibertyCore.Gateway` + `schemas/gateway.proto`) | Yes (`loopbackIpAliases`) |

> [!NOTE]
> **Wire ↔ Internal Opcode XOR Mapping:** Every `0x1234XXXX` wire opcode maps 1-to-1 with the client's 16-bit internal opcode via **`InternalOpcode = (uint16)(WireOpcode ^ 0x12345678)`** (`WireOpcode = 0x12340000 | (InternalOpcode ^ 0x5678)`), e.g., `0x12346F78` (`ZonePlayerAppearanceNotifyS2C`) ↔ `0x3900`, `0x12344474` (`ZoneEntityCombatStateNotifyS2C`) ↔ `0x120C`, `0x12347F79` (`ZonePlayerLoadResponseS2C`) ↔ `0x2901`, `0x1234F658` (`GateAuthResponseS2C`) ↔ `0xA020`. Exposed via `GateOpcodes.ToInternalOpcode` / `WorldOpcodes.ToWireOpcode` in `src/LibertyCore.Shared/Packets/PacketContracts.cs`.

### Steam Infrastructure (Do Not Redirect)

| Hostname / Endpoint | Port | Resolved IP(s) | Role |
| :--- | :--- | :--- | :--- |
| `p2p-syd1.discovery.steamserver.net` | DNS (`53`) | `103.10.125.24`, `103.10.125.42` | Steam P2P / SDR relay discovery |
| `store.steampowered.com` | `443` | `23.221.134.121` | Steam storefront / client web |
| `103.10.125.22` (Steam CM) | `27018` | `103.10.125.22` | Steam connection manager (TLS `17 03 03 ...` observed in `loopback.pcapng`) |

### Captured Redirected TLS Sessions (`captures/https_443_20261205_*.log`)

Six redirected loopback connections (`127.0.0.1:443 -> 127.0.0.1:5001`) were logged by `LibertyCore.PacketLogger`. Every session contained only a raw `[C2S]` TLS `ClientHello` and **0 `[S2C]` bytes** (and no `captures/http_control_*.log` was produced), because `ControlApi` did not yet have an ASP.NET Core HTTPS dev/local certificate to complete the TLS handshake.

| # | Capture File | Started (Local) | `[C2S]` Bytes | SNI Hostname | ALPN | TLS Versions | Client TLS Stack Fingerprint | `[S2C]` Bytes | Duration |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| 1 | `https_443_20261205_111526.log` | `11:15:26.055` | `517` | `lagavulin.ncsoft.com` | `http/1.1` | 1.3, 1.2 | OpenSSL/BoringSSL (512B padded) | `0` | `+38ms` |
| 2 | `https_443_20261205_111526_01.log` | `11:15:26.082` | `517` | `lagavulin.ncsoft.com` | `http/1.1` | 1.3, 1.2 | OpenSSL/BoringSSL (retry #1) | `0` | `+3ms` |
| 3 | `https_443_20261205_111526_02.log` | `11:15:26.087` | `517` | `lagavulin.ncsoft.com` | `http/1.1` | 1.3, 1.2 | OpenSSL/BoringSSL (retry #2) | `0` | `+2ms` |
| 4 | `https_443_20261205_111534.log` | `11:15:34.089` | `449` | `tlcrash.gg.nc.com` | *(none)* | 1.3, 1.2 | Windows SChannel / WinHTTP | `0` | `+25ms` |
| 5 | `https_443_20261205_111541.log` | `11:15:41.168` | `517` | `mobileappconfig.g.nc.com` | `http/1.1` | 1.3–1.0 | libcurl/OpenSSL (NPN + ALPN) | `0` | `+18ms` |
| 6 | `https_443_20261205_111544.log` | `11:15:44.522` | `449` | `tlcrash.gg.nc.com` | *(none)* | 1.3, 1.2 | Windows SChannel / WinHTTP (retry) | `0` | `+4ms` |

> [!IMPORTANT]
> No decrypted HTTP routes, JSON payloads, or Protobuf bodies were captured in `captures/https_443_20261205_*.log` (`schemas/auth.proto` remains `TBD` until TLS termination completes and `captures/http_control_YYYYMMDD.log` records decrypted requests).

### Decrypted HTTP/HTTPS Requests (`captures/http_control_20261205.log`)

After `LibertyCore.ControlApi` served the multi-SAN certificate on `https://127.0.0.1:5001`, the client completed TLS to `lagavulin.ncsoft.com` and sent **5 decrypted `HTTP/1.1` `GET` requests** (all with `Accept: */*`, `Host: lagavulin.ncsoft.com`, and empty request bodies):

| Timestamp | Method | Host | Path | Request Body | Observed Status |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `11:29:22.495` | `GET` | `lagavulin.ncsoft.com` | `/win/86713db3-1e95-4bae-9f33-8db3c8ea1f40/def.ec.key` | `<empty>` | `200` (catch-all `{}`) |
| `11:29:22.563` | `GET` | `lagavulin.ncsoft.com` | `/win/86713db3-1e95-4bae-9f33-8db3c8ea1f40/def.ec.key` | `<empty>` | `200` (retry) |
| `11:29:22.568` | `GET` | `lagavulin.ncsoft.com` | `/win/86713db3-1e95-4bae-9f33-8db3c8ea1f40/def.ec` | `<empty>` | `200` (catch-all `{}`) |
| `11:29:23.746` | `GET` | `lagavulin.ncsoft.com` | `/win/86713db3-1e95-4bae-9f33-8db3c8ea1f40/pef.ec.key` | `<empty>` | `200` (catch-all `{}`) |
| `11:29:23.753` | `GET` | `lagavulin.ncsoft.com` | `/win/86713db3-1e95-4bae-9f33-8db3c8ea1f40/pef.ec` | `<empty>` | `200` (catch-all `{}`) |

- **Cross-Referenced 11:29 TLS Sequence (`captures/https_443_20261205_112922.log` .. `112946_01.log`):**
  - `11:29:22`–`11:29:23` (`lagavulin.ncsoft.com`, 5 sessions): TLS succeeded against `127.0.0.1:5001` and produced the 5 `GET /win/...` requests above.
  - `11:29:33` & `11:29:46` (`tlcrash.gg.nc.com`, 3 sessions, Windows SChannel): Did not complete HTTP (untrusted self-signed cert).
  - `11:29:40` (`mobileappconfig.g.nc.com`, 1 session, libcurl/OpenSSL): Did not complete HTTP (untrusted self-signed cert), stalling progression to `api.g.nc.com` and `kilchoman.ncsoft.com`.
- **Binary `.ec` / `.ec.key` Payloads:** Exact upstream response schema for `/win/{appGuid}/{def,pef}.ec{.key}` remains `TBD` (no cached `def.ec`, `pef.ec`, `def.v1`, `pbf.v1`, or `mobileappconfig` files exist in `%LOCALAPPDATA%\TL`, `%LOCALAPPDATA%\NCSOFT`, `%PROGRAMDATA%\NCSOFT`, or the game install directory; no binary Protobuf payloads observed yet).

### Client-Side `MobileAppConfig` Route & `libcurl` Error (`%LOCALAPPDATA%\TL\Saved\Logs\TL.log`)

- **TL Client Version:** `1.493.12.11086`
- **Verified Request URL:**
  `GET https://mobileappconfig.g.nc.com/MobileAppConfigSdk/app/key?app_id=34E7ECE8-3A35-4A5B-A214-A7B8242E4923&app_config_type_key=WINDOWS_STEAM`
- **Verified Client Error:**
  `libcurl error: 60 (Peer certificate cannot be authenticated with given CA certificates)` → `SSL certificate problem: self signed certificate` (`X509_V_ERR_DEPTH_ZERO_SELF_SIGNED_CERT`)
- **Diagnosis & Fix:** UE4's `FCurlHttpManager` loads Windows Trusted Root CAs into OpenSSL's `X509_STORE`, and OpenSSL rejects a depth-0 `CA:FALSE` self-signed leaf certificate as a trust anchor. `LocalHttpsCertificateProvider` now generates a **2-tier local PKI** (`libertycore-root-ca.cer` with `CA:TRUE` + `KeyCertSign` signing `libertycore-server.pfx` with `CA:FALSE` + SANs). Trust `captures/certs/libertycore-root-ca.cer` in `Cert:\CurrentUser\Root` to unblock `MobileAppConfigSdk/app/key`.

### Multi-Run Diff (`11:29` .. `19:06–19:08` vs `19:20–19:22` untruncated)

Comparing `captures/tcp_10000_full.pcapng` (`213 KB`, `1,714` untruncated packets across both `193.203.4.8:10000` (`AS`) and `193.203.4.1:10000` (`EU`)) against `captures/tcp_10000_20261205_190700.log` (`8,609` B) reveals the **exact truncated fields that blocked Server Selection**, plus the **World Select -> Lobby endpoint redirect (`0x1234F653` -> `0x1234F654` -> `host:11003`)**:

| Run Window | Decrypted HTTP (`http_control_20261205.log`) | Redirected TLS Sequence (`https_443_*.log`) | `tcp_*.log` (`port 10000`) |
| :--- | :--- | :--- | :--- |
| `11:29` | 5 `GET` requests to `lagavulin.ncsoft.com` (`/win/86713db3-1e95-4bae-9f33-8db3c8ea1f40/{def,pef}.ec{.key}`, catch-all `{}`) | `lagavulin.ncsoft.com` (x5) → `tlcrash.gg.nc.com` (x1) → `mobileappconfig.g.nc.com` (x1) → `tlcrash.gg.nc.com` (x2) | None |
| `11:35` | Identical 5 `GET` requests (`lagavulin.ncsoft.com`, catch-all `{}`) | Identical 9-session sequence (`https_443_20261205_113527.log` .. `113545_01.log`) | None |
| `11:37` | Identical 5 `GET` requests (`lagavulin.ncsoft.com`, `200 OK` empty `application/octet-stream`) | Identical 9-session sequence (`https_443_20261205_113709.log` .. `113731_01.log`) | None |
| `11:45–11:46` | Identical 5 `GET` requests (`lagavulin.ncsoft.com`, `11:45:50.198`–`11:45:50.411`) | Full bidirectional `[C2S]`/`[S2C]` captured across all 9 sessions (`https_443_20261205_114550.log` .. `114609_01.log`) | None |
| `11:54` | Identical 5 `GET` requests (`lagavulin.ncsoft.com`, `11:54:13.065`–`11:54:13.265`) | Identical 9-session sequence (`https_443_20261205_115412.log` .. `115431_01.log`; `mobileappconfig.g.nc.com` in `115428.log` still emits `15 03 03 00 02 02 30` `unknown_ca`) | None |
| `17:27–17:28` | Identical 5 `GET` requests (`lagavulin.ncsoft.com`, `17:27:48.064`–`17:27:48.282`) | Identical 9-session sequence (`https_443_20261205_172747.log` .. `172807_01.log`); new CA-signed server cert served (`[S2C] 1485B`), but `mobileappconfig.g.nc.com` (`172803.log`) still emitted `15 03 03 00 02 02 30` `unknown_ca` because `libertycore-root-ca.cer` was lazily generated at `17:27:47` (10s after `Launcher` built `merged-ca-bundle.pem` from legacy `libertycore-dev.cer`) and was not yet imported into `Cert:\CurrentUser\Root` | None |
| `17:35` | 5 `GET` (`lagavulin.ncsoft.com`, `17:35:02.678`–`17:35:02.904`) + **8 `POST /api/3/envelope/`** (`tlcrash.gg.nc.com`, `17:35:10.783`–`17:35:10.795` & `17:35:24.175`) + **1 `GET /MobileAppConfigSdk/app/key`** (`mobileappconfig.g.nc.com`, `17:35:17.895`) | 7 full TLS 1.3 + HTTP/1.1 sessions (`173502.log`..`173502_04.log`, `173510.log` 60 KB keep-alive, `173517.log` 19 KB); **zero `unknown_ca` alerts**. Progression halted in `UNcConfigurationAPI::LoadConfiguration` because `{}` lacked `ConfigSymmetricKey.value` | None |
| `17:41` | 5 `GET` (`lagavulin.ncsoft.com`, `17:41:06.790`–`17:41:07.011`) + 1 `GET /MobileAppConfigSdk/app/key` (`17:41:22.077`, received `{"value": "..."}`) + 1 `POST /api/3/envelope/` (`tlcrash.gg.nc.com`, `17:41:26.372`) | 7 full TLS 1.3 + HTTP/1.1 sessions (`174106.log`..`174107_01.log`, `174122.log` 20 KB, `174126.log` 16 KB). Cleared `[100109]`; progressed to `[100125] Fail Decryption ConfigSymmetricKey` | None |
| `17:47–17:48` | 5 `GET` (`lagavulin.ncsoft.com`, cached) + `GET /MobileAppConfigSdk/app/key` (cached `356B`) + **new `GET /MobileAppConfigSdk/app/policy`** (cached `2,660B`) + **new `PUT /deviceinfo/v1.0/subject/devices/tag/{tag}`** + **2x `GET /geolocations/v1.0/me`** + **new `POST /sessions/v1.0/login_sessions;token`** (`api.g.nc.com`) + `POST /api/3/envelope/` | 9 full TLS 1.3 + HTTP/1.1 sessions (`174739.log`..`174802.log`, up to 121 KB). Decrypted `app_key` & `app_policy` cleanly; halted in `NCAuthStep OnLoginCallback` (`[100109] Failed to get session or login_session_id field`) | None |
| `17:54–17:55` | 5 `GET` (`lagavulin.ncsoft.com`, offline cached) + `app/key` & `app/policy` (offline cached) + `PUT /deviceinfo/...` + 2x `GET /geolocations/v1.0/me` + `POST /sessions/v1.0/login_sessions;token` (accepted!) + **new `POST /sessions/v1.0/sessions`** (`api.g.nc.com`, `NCSDK-ReqId: 7`) + `POST /api/3/envelope/` | 9 full TLS 1.3 + HTTP/1.1 sessions (`175450.log`..`175556.log`). Accepted Step 1 login & signed fresh JWT with our issued `session`; halted in `OnLogin Callback` missing 6 string fields (`game_account_id`, `login_name`, `user_name`, `user_id`, `session`, `session_secret`) → `PacketErrorMessageBox (100201)` | None |
| `18:00–18:02` | `lagavulin` + `mobileappconfig` (`app/key`, `app/policy`, **new `POST /app/policy/maintenance`** cached `56B`) + **`POST kilchoman.ncsoft.com/`** (`Firehose_20150804.PutRecord`) + **`GET /account/v1.0/me/{user_credentials,Country}`** + **`GET/PUT /storage/v1.0/buckets/TL.GAME.{guid}/objects/...`** + **`POST /sessions/v1.0/authn_token`** (`{"app_id":"9D3DBCE0-DFD0-4249-B786-E273AD7BF98C"}`) | 13 TLS 1.3 + HTTP/1.1 sessions (`180035.log`..`180159.log`; `180050_01.log` 494 KB persistent `api.g.nc.com` keep-alive). Client reached **Title Screen / Region Select**; after user pressed **Enter**, called `authn_token` and opened `FTcpConnection` to remote Gate server (`kTimeoutByGate(1)`) | None (Gate host/port not yet redirected to `127.0.0.1:9000`) |
| `18:10–18:11` | Identical bootstrap/login/account/storage + `app/policy/maintenance` + `POST /sessions/v1.0/authn_token` (`18:11:02.797`, `2ms`); **zero `LogJson` errors** | Served offline/locally; `Get-NetTCPConnection` + `TL.log` verified `TL.exe` immediately connected to **`193.203.4.8:10000`** (`CloseWait`, zero DNS entry → literal IPv4 Gate address) | None (next run routes `193.203.4.8:10000` → `PacketLogger` `0.0.0.0:10000` → `Gateway` `127.0.0.1:7000`) |
| `18:19` | Identical bootstrap/login/account/storage + `app/policy/maintenance` (`18:19:48.900`, `0ms`) + `POST /sessions/v1.0/authn_token` (`18:19:49.000`, `2ms`, plus post-disconnect retry at `18:19:53`); **zero new HTTP routes or `LogJson` errors** | `181945_01.log` (178 KB), `181945_02.log` (67 KB), `181946_01.log` (43 KB) — all TLS 1.3 + HTTP/1.1 sessions succeeded cleanly | **`tcp_10000_20261205_181948.log`** (`0.0.0.0:10000 -> 127.0.0.1:7000`): **`[C2S]` `+1ms` 8 bytes `09 4A 6C B0 5D F6 34 12`** (`0` `[S2C]` bytes); `Gateway` closed socket at `+24ms` on placeholder `uint32` length check, `12ms` before `authn_token` returned (`+36ms`) |
| `18:25–18:27` | Identical bootstrap/login/account/storage + `app/key` (`18:27:21.292`) + `app/policy/maintenance` (`18:27:21.339`) + `POST /sessions/v1.0/authn_token` (`18:27:21.405`, `0ms`) + `kilchoman` (`18:28:48.891`); **zero new HTTP routes or `LogJson` errors** | `https_443_20261205_182547_02.log` (35 KB, persistent `api.g.nc.com` keep-alive, clean `close_notify` at `+93766ms`) & `https_443_20261205_182721.log` (30 KB, `mobileappconfig.g.nc.com` `app/key` + `app/policy/maintenance`) | **`tcp_10000_20261205_182721.log`** (finalized `18:37:37`, `+616,430ms`, 12 `[C2S]` frames, `0` `[S2C]` bytes): `+0ms` `8B` `GateHeartbeat` (`0x1234F65D`), **`+44ms` `99B` `GateAuthRequest` (`0x1234F661`, 91B `proto3` carrying the 43-char `authn_token`)**, plus 10 more `GateHeartbeat` frames (`+25.7s`, then every `60.0s` up to `+565.7s`) |
| `18:28–18:41` | `131,555`-byte `POST kilchoman.ncsoft.com/` batch (`18:28:48.891`), followed by identical `18:41:22`–`18:41:40` bootstrap/login/account/storage/maintenance/`authn_token` sequence (`18:41:40.919`, `2ms`); **zero new HTTP routes** | `https_443_20261205_182848.log` (`658,834 B` Firehose TLS upload) & `https_443_20261205_184138_02.log` (`19,659 B` clean TLS 1.3 close at `+2208ms`) | **`tcp_10000_20261205_184140.log`** (`1,172 B`, 3 `[C2S]` frames, `0` `[S2C]` bytes): still routed to `PacketLogger` because `LoopbackAliasManager.Cleanup` skipped `"enabled": false` aliases; confirmed `authn_token` rotated (`"yzkrbUMnLSpRx1YkU_nj6YU9UnSDNLRv_JHYTaZD5HM"`) while `language_code` (`"en"`), `client_guid` (`"9520CB18-4E37-F87D-A2A0-D5B91FD6C00F"`), field `7` (`1`), and field `11` (`2`) persisted identically |
| `18:44–18:56` | `18:44:39.018`: single `POST kilchoman.ncsoft.com/` (`+3ms`); live unredirected `18:54`–`18:56` run talked directly to `lagavulin`/`api.g.nc.com`/`193.203.4.8:10000` | Unredirected passive capture (`captures/tcp_10000.pcapng`, Ethernet snaplen `128B`) | **`captures/tcp_10000.pcapng`** (`192.168.1.137:54874 <-> 193.203.4.8:10000`, `62` unique frames, **14 opcodes**): decoded full bidirectional handshake (`0x1234F65D->5E`, `0x1234F661->58`, `0x1234F635->36`, `0x1234F628->29`, `0x1234F65A->5B` `DrakePwn`, `0x1234F679->7A` `10s` FileTime ping, `0x1234F615->16` `3s` ClientTime ping) |
| `19:06–19:08` | Full local login + **2 new `api.g.nc.com` GET routes** (`19:07:00.617`): `/mpay/v1.0/payments/rebilling/count` and `/conti-view/v1.0/contents/tlglobal/tl-ignore-steam-dlc?lang=ko-KR` | All TLS sessions local; client reached **Server Selection** UI (`TL.log`: `ServerData RealmGroup Count [0] != AppConfig RealmGroup Count [3]`, `Not Found RealmGroup, RealmGroupID : -1`) | **`tcp_10000_20261205_190700.log`** (`8,609` B): local `Gateway` completed full 14-opcode handshake (`5D->5E`, `61->58`, `35->36`, `28->29`, `5A->5B`), retried `0x1234F65D->5E` at `+39.2s`, sustained both keep-alive loops to `+60s`, and sent **`[C2S] 0x1234F67F`** (`10B`, `08 01` `GateDisconnectNotify`) on exit |
| `19:20–19:22` | Unredirected live capture (no `http_control` changes; `tlcrash` Sentry session at `19:08:00`) | Unredirected live session (`--pkt-size 0`, `all caplen == origlen`); `TL.log` shows Gate (`193.203.4.8:10000` `AS` -> `193.203.4.1:10000` `EU`) followed by TCP connection to **`193.203.4.5:11003`** on server select | **`captures/tcp_10000_full.pcapng`** (`AS` `904`/`7372` B + `EU` `1074`/`7648` B): decoded full `GateWorldListBody` (`#3 GateLobbyEndpoint`), full `0x1234F65B` (`#3=12`, `#4` timestamp, `#5 GateWorldListBody`, `#6`, `#7` + immediate `0x1234F65E`), and **new opcodes `0x1234F653` -> `0x1234F654` (`GateSelectWorld`) + `0x1234F625`** |

**Verified `11:45–11:46` Bidirectional TLS Traces:**
- **`lagavulin.ncsoft.com` (`114550.log` .. `114550_04.log`, 5 sessions — SUCCEEDED):**
  - Full TLS 1.3 + HTTP/1.1 exchange: `[C2S] 517B` `ClientHello` → `[S2C] 1411B` `ServerHello` + cert → `[C2S] 80B` Finished + `128–132B` encrypted `GET /win/...` → `[S2C] 103B` `NewSessionTicket` + `154B` encrypted `HTTP/1.1 200 OK` → `[C2S] 24B` `close_notify`.
- **`mobileappconfig.g.nc.com` (`114605.log`, 1 session — BLOCKED BY `unknown_ca`):**
  - `[C2S] 517B` `ClientHello` → `[S2C] 1411B` `ServerHello` + `libertycore-dev` cert → **`[C2S] 7B` TLS Fatal Alert (`15 03 03 00 02 02 30`: level `2` = fatal, description `48` / `0x30` = `unknown_ca`)** → `[S2C] 24B` → closed (`+10ms`).
  - Confirms the libcurl/OpenSSL stack behind `mobileappconfig.g.nc.com` does **not** trust the Windows Root store (uses a bundled CA bundle or certificate pinning) and aborts before sending any HTTP request, preventing progression to `api.g.nc.com`, `kilchoman.ncsoft.com`, `tl3dweb.ncsoft.com`, or TCP port `9000`.
- **`tlcrash.gg.nc.com` (`114558.log`, `114609.log`, `114609_01.log`, 3 sessions — TLS SUCCEEDED, THEN TCP RST):**
  - `[C2S] 449B` `ClientHello` → `[S2C] 1461B` `ServerHello` + cert → `[C2S] 80B` `ChangeCipherSpec` + Finished → `[S2C] 103B` `NewSessionTicket`, confirming Windows SChannel trusted `libertycore-dev.cer`, followed by immediate client TCP RST before any HTTP data.
- **`17:27–17:28` Root Cause (Lazy PKI Generation Timing):**
  - `LibertyCore.ControlApi` previously resolved `LocalHttpsCertificateProvider` lazily inside Kestrel's `ServerCertificateSelector` on the first incoming TLS connection (`17:27:47`), 10s after `LibertyCore.Launcher` started (`17:27:37`) and silently fell back to legacy `libertycore-dev.cer`. `ControlApi` now resolves `LocalHttpsCertificateProvider` eagerly at startup so `libertycore-root-ca.{cer,pem,pfx}` and `libertycore-server.pfx` exist on disk before `Launcher` or the game connects.

### 5:35 PM Decrypted Requests (`tlcrash.gg.nc.com` & `mobileappconfig.g.nc.com`)

1. **`POST https://tlcrash.gg.nc.com/api/3/envelope/` (`http_control_20261205.log` lines 271–649, 670–706):**
   - **Headers:** `Host: tlcrash.gg.nc.com`, `User-Agent: sentry.native.unreal/0.14.1`, `Content-Type: application/x-sentry-envelope`, `x-sentry-auth: Sentry sentry_key=..., sentry_version=7, sentry_client=sentry.native.unreal/0.14.1`.
   - **Body:** 3-line newline-delimited JSON Sentry envelope (`{"dsn":"..."}` / `{"type":"session","length":...}` / `{"init":true,"sid":"...","status":"exited","did":"...","errors":0,"started":"...","duration":...,"attrs":{"release":"TL@1.493.3.0","environment":"Release"}}`). Returns `HTTP 200`.

2. **`GET https://mobileappconfig.g.nc.com/MobileAppConfigSdk/app/key?app_id=34E7ECE8-3A35-4A5B-A214-A7B8242E4923&app_config_type_key=WINDOWS_STEAM` (`http_control_20261205.log` lines 651–668):**
   - **Headers:**
     - `Accept: application/json`
     - `User-Agent: NCMop/3.32.0 (34E7ECE8-3A35-4A5B-A214-A7B8242E4923/1.493.12.11086; Windows; en-US; GB)`
     - `Authorization: JWT <RS256>` (decoded header `{"alg":"RS256","typ":"JWT"}`, decoded payload `{"iat":"<unix_sec>","iss":"34E7ECE8-3A35-4A5B-A214-A7B8242E4923","access_token":"<redacted-guid>","typ":"session"}`)
     - `Content-Type: application/json; charset=utf-8`, `Content-Length: 0`
     - `NCSDK-ReqId: 1`
     - `Client-Context: os="Windows 10.0.26300.1.768.64bit", os-legacy="NGP_WIN", lang="en-US", device="AuthenticAMD|AMD Ryzen 7 7800X3D 8-Core Processor"`
     - `Client-Game-Context: sdk-v="3.32.0", game-appid="34E7ECE8-3A35-4A5B-A214-A7B8242E4923", game-v="1.493.12.11086", game-engine="unreal"`
     - `X-B3-TraceId`, `X-B3-SpanId`, `X-B3-Sampled: 0`, `Device-Tag`
   - **Verified Response Requirement (`%LOCALAPPDATA%\TL\Saved\Logs\TL.log` lines 537–543):**
     - Returning `{}` caused:
       - `LogJson: Warning: Field value was not found.`
       - `LogJson: Error: Json Value of type 'Null' used as a 'String'.`
       - `LogNCCommonService: Error: NCAuthStep UNcConfigurationAPI::LoadConfiguration Fail : [100109] Failed to get value field in ConfigSymmetricKey`
     - Returning `{"value": "<placeholder>"}` at `17:41:22` cleared `[100109]` and all `LogJson` errors, then hit:
       - `LogNCCommonService: Error: NCAuthStep UNcConfigurationAPI::LoadConfiguration Fail : [100125] Fail Decryption ConfigSymmetricKey` (`%LOCALAPPDATA%\TL\Saved\Logs\TL.log` at `17.41.22:331`)
     - Required JSON shape: `{"value": "<server-encrypted key string>"}` (`ConfigSymmetricKey.value` is decrypted client-side using a client-embedded key).
   - **Record-Once Upstream Bootstrap Cache (`UpstreamBootstrapRecorder`):**
     - When `captures/assets/` is missing an asset and `RecordMissingBootstrapAssets` is `true`, `LibertyCore.ControlApi` performs a one-time direct-IP HTTPS fetch strictly for the two allowlisted public bootstrap hosts (`mobileappconfig.g.nc.com` → `216.107.253.9`, `lagavulin.ncsoft.com` → `3.175.115.50`), saves the verified response under `captures/assets/`, and serves it offline on every subsequent run. `api.g.nc.com`, `kilchoman.ncsoft.com`, and `tlcrash.gg.nc.com` are never forwarded upstream.

### 5:47–5:48 PM Decrypted Phase 3 Platform Auth Requests (`mobileappconfig.g.nc.com` & `api.g.nc.com`)

1. **`GET https://mobileappconfig.g.nc.com/MobileAppConfigSdk/app/policy?app_id=34E7ECE8-3A35-4A5B-A214-A7B8242E4923&app_version=1.0.0&app_config_type_key=WINDOWS_STEAM` (`http_control_20261205.log` lines 844–862):**
   - **Headers:** `NCSDK-ReqId: 2`, `NCSDK-CallbackId: <hex>`, `Authorization: JWT` (`typ:"session"`), `Device-Tag`.
   - **Response:** Encrypted JSON payload `{"value":"..."}` (`2,660` bytes), cached offline at `captures/assets/mobileappconfig/app_policy_28a028eb.json`.

2. **`PUT https://api.g.nc.com/deviceinfo/v1.0/subject/devices/tag/{deviceTag}` (`http_control_20261205.log` lines 864–932):**
   - **Headers:** `NCSDK-ReqId: 4`, `Authorization: JWT` (`typ:"app"`), `Client-Game-Context` (adds `game-store="steam"`), `Device-Tag`.
   - **Body (`765` bytes JSON):** `{"device":{"hardware_spec":{"cpu":...,"ram":...,"storage":...,"gpu":...},"software_spec":{"os":...},"network":{"ips":[...]},"user_settings":{"display":...,"user_settings_language":...,"user_settings_region":...,"user_settings_timezone":...}}}`.
   - **Response:** `200 OK` `{}` accepted cleanly with zero `LogJson` errors.

3. **`GET https://api.g.nc.com/geolocations/v1.0/me?country=true&city=true&coordinates=true` (`http_control_20261205.log` lines 934–972):**
   - **Headers:** `NCSDK-ReqId: 3` & `5`, `NCSDK-CallbackId`, `Authorization: JWT` (`typ:"session"`), `Device-Tag`.
   - **Response:** `200 OK` `{}` accepted cleanly with zero `LogJson` errors.

4. **`POST https://api.g.nc.com/sessions/v1.0/login_sessions;token` (`http_control_20261205.log` lines 974–1086):**
   - **Headers:** `NCSDK-ReqId: 6`, `NCSDK-CallbackId`, `Authorization: JWT` (`typ:"session"`), `Device-Tag`, `Content-Type: application/json; charset=utf-8`.
   - **Request Body (`1,440` bytes JSON):**
     ```json
     {
       "auth_provider_code": "steam",
       "authn_token": "<Base64 Steam AuthSessionTicket (redacted)>",
       "persistent": true,
       "store_dedicated_auth": {
         "auth_provider_code": "steam",
         "authn_token": "<Base64 Steam AuthSessionTicket (redacted)>"
       }
     }
     ```
   - **Verified Response Requirement (`%LOCALAPPDATA%\TL\Saved\Logs\TL.log` at `17.47.58:048`–`058`):**
     - Returning `{}` caused:
       - `LogJson: Warning: Field session was not found.` / `Json Value of type 'Null' used as a 'String'.`
       - `LogJson: Warning: Field login_session_id was not found.` / `Json Value of type 'Null' used as a 'String'.`
       - `LogNCAuthPlatformService: Error: NCAuthStep OnLoginCallback Fail ErrorCode[100109] Message[Failed to get session or login_session_id field]`
     - Required JSON shape: `{"session":"<string>","login_session_id":"<string>"}` (`// TODO: Unverified wire field` — additional optional fields beyond `session` and `login_session_id` remain `TBD` until the next client run).

5. **`POST https://api.g.nc.com/sessions/v1.0/sessions` (`http_control_20261205.log` lines 1417–1443):**
   - **Headers:** `NCSDK-ReqId: 7`, `NCSDK-CallbackId`, `Authorization: JWT` (`typ:"session"`, `access_token:"<Step 1 issued session>"`), `Device-Tag`, `Content-Type: application/json; charset=utf-8`.
   - **Request Body (`59` bytes JSON):**
     ```json
     {"login_session_id":"<Step 1 issued login_session_id GUID>"}
     ```
   - **Verified Response Schema (`%LOCALAPPDATA%\TL\Saved\Logs\TL.log` at `17.55.06:946`–`963`):**
     - Returning `{}` triggered 6 missing-string-field errors followed by `NCGH::SAI Fail[ACCOUNT_ID][1]`, `OnLogin Callback : Login Name is Empty`, and `PacketErrorMessageBox (100201)`:
       ```json
       {
         "game_account_id": "<string>",
         "login_name": "<string>",
         "user_name": "<string>",
         "user_id": "<string>",
         "session": "<string>",
         "session_secret": "<string>"
       }
       ```
     - (`// TODO: Unverified wire field` — additional optional fields beyond these 6 strings remain `TBD` until the next client run.)

### 6:00–6:02 PM Post-Login Lobby, Cloud Storage & Gate Auth Requests

1. **`POST https://kilchoman.ncsoft.com/` (`http_control_20261205.log` line 1801):**
   - **Headers:** AWS SigV4 `Authorization: AWS4-HMAC-SHA256 ...us-west-2/firehose/aws4_request`, `X-Amz-Target: Firehose_20150804.PutRecord`, `Content-Type: application/octet-stream`, `Content-Length: 368`.
   - **Response:** `200 OK` `{"RecordId": "<hex>"}` telemetry sink.

2. **`GET https://api.g.nc.com/account/v1.0/me/user_credentials` (`http_control_20261205.log` line 1842 & `TL.log` `18.00.51:138`):**
   - **Verified Response Requirement:** `Field user_credentials was not found` / expected `Array` → `{"user_credentials": []}` (`// TODO: Unverified wire field` for element shape when non-empty).

3. **`GET https://api.g.nc.com/account/v1.0/me/Country` (`http_control_20261205.log` line 1882 & `TL.log` `18.00.51:205`):**
   - **Verified Response Requirement:** `Field country_code was not found` / expected `String` → `{"country_code": "AU"}`.

4. **Cloud Settings Storage (`api.g.nc.com/storage/v1.0/buckets/TL.GAME.{accountGuid}`, `http_control_20261205.log` lines 1862–3783):**
   - `GET /storage/v1.0/buckets/{bucketName}`
   - `GET /storage/v1.0/buckets/{bucketName}/objects/{objectKey}` (`KUSER`, `KGAMEPADINPUTSETTINGS`, `KREALMGROUP`, `KUSEROPTIONDEVELOPMENT`, `KUSERINPUTSETTINGS`, `kRealmGroup`, `kUserOptionDevelopment`, `kUser`)
   - `PUT /storage/v1.0/buckets/{bucketName}/objects/{objectKey}` with JSON body `{"value":"{\r\n\t\"UID\": \"...\",\r\n\t\"TIME\": \"...\",\r\n\t\"VER\": \"1.0.0\",\r\n\t\"OBJ\": \"...\"\r\n}"}` (`kRealmGroup` stores `"OBJ": "5"` for selected realm group). Persisted locally under `captures/storage/{bucketName}/{key}.json` (`// TODO: Unverified wire field` — response `{}` accepted cleanly).

5. **`POST https://mobileappconfig.g.nc.com/MobileAppConfigSdk/app/policy/maintenance` (`http_control_20261205.log` line 3803):**
   - **Request Body (`243` bytes):** `{"app_id":"34E7ECE8-3A35-4A5B-A214-A7B8242E4923","app_version":"1.0.0","platform_type":"1","language_code":"en-US","time_zone":"+09:00","app_config_type_key":"WINDOWS_STEAM","check_value":"04:7c:16:eb:65:e3","is_maintenance_time_required":"1"}`.
   - **Response:** `{"value":"<44B base64>"}` (`56` bytes), recorded offline at `captures/assets/mobileappconfig/app_policy_maintenance.json`.

6. **`POST https://api.g.nc.com/sessions/v1.0/authn_token` (`http_control_20261205.log` line 3842):**
   - **Headers:** `NCSDK-ReqId: 26`, `Authorization: JWT` (`typ:"session"`), `Device-Tag`.
   - **Request Body (`49` bytes):** `{"app_id":"9D3DBCE0-DFD0-4249-B786-E273AD7BF98C"}` (Game/Gate App ID).
   - **Response (`ControlApi`):** Issues a short-lived gate token in `ISessionTokenStore` and returns `{"authn_token":"<token>"}` (`// TODO: Unverified wire field` — confirm exact fields once Gate TCP traffic is captured).
   - **Subsequent Client Action (`TL.log` `18.01.50:221`–`361`):** Opens `FTcpConnection` to the remote Gate Server (`kTimeoutByGate(1) Disconnected from the account server`). Redirecting the Gate hostname/port into `LibertyCore.PacketLogger` → `LibertyCore.Gateway` is required to capture the first raw game TCP frames.

### 11:52–11:53 PM Local Character Creation & Enter World Handoff (`captures/tcp_10000_20261205_235213.log` & `TL.log`)

- **Gate Exchange Confirmed Working (`LibertyCore.Gateway` -> PostgreSQL `libertycore.characters`):**
  - `[C2S] 0x1234F612` (`252B` frame, `+84536ms`) persisted character `character_id=45519275`, `slot_index=0`, `world_id=10858`, `zone_id=20202`, `(-856133.6, 630478.2, -51117.01)` in PostgreSQL, and replied `[S2C] 0x1234F613` (`327B`) + `0x1234F65E` (`93B`).
  - `[C2S] 0x1234F622` (`13B`, `character_id=45519275`, `+84850ms`) stored `last_transfer_ticket='7E7ABEBF-FAD0-4058-846E-22483AF736C5'` and replied `[S2C] 0x1234F623` (`10B`) -> `0x1234F625` (`10B`) -> `0x1234F626` (`86B`: `world_host="127.0.0.1"`, `world_port_hint=22000`, `zone_id=20202`, `ticket`) -> `0x1234F62F` (`8B`).
  - `TL.exe` accepted `0x1234F626` cleanly and connected to `127.0.0.1:11000` (`RemoteEndpoint(127.0.0.1:11000)` in `TL.log` at `23:53:41.540`).
- **Root Cause of Disconnect at `23:53:41.540`:**
  - `LibertyCore.PacketLogger` was bound on `0.0.0.0:11000` -> `127.0.0.1:11100` and `0.0.0.0:11003` -> `127.0.0.1:11103`, but `LibertyCore.World` was not running, causing `PacketLogger` upstream `ConnectAsync("127.0.0.1", 11100)` to fail with `ConnectionRefused` before creating `CaptureSessionWriter` (no `tcp_11000_*.log` created).
  - `TcpForwardingListener` now creates `CaptureSessionWriter` before `upstream.ConnectAsync` so failed upstream connects still write `captures/tcp_<port>_*.log`, and `ControlApi` `POST /mobile_warehouse/v1.0/my/items` now returns `{"params":{},"items":[]}` to resolve `LogJson: Field params is of the wrong type`.

### 2026-12-15 Verified C2S Cast/Trigger/TargetSelect Payloads (live session)

- **`0x12344473` = `ZoneActionOrSkillCastRequest` (`schemas/world.proto`):** verified on a live session: `#2 base_skill_hash` = SkillSet `wire_skill_hash` (e.g. Staff AoeTeleport `1936879584`, Staff defense `1924210320`, GS Precision Dash `1898294348`); `#3 skill_hash` = cast variant wire hash `2 * TLSkill.UID` (e.g. `1936858852` AoeTeleport, `1937417388` Rolling defense, `1911937964` Precision Dash); `#7 position` = caster pos; `#8 target_position` = target/aim pos (equals `#7` on self-cast, dash destination on dash); `#9 target_entity_id` = selected target (`26126126` self, `26920002` hostile NPC, `1` unset); `#1`, `#4`, `#13` remain unverified (`#13` only on 70B defense cast). This replaces the old payload-length heuristics (`53B`/`54B`/`55–58B`/`65–71B` documented in older entries below, now obsolete).
- **`0x12344457` = `ZoneSkillTriggerRequest`:** `#1 base_skill_hash` = basic-attack SkillSet base hash (`0x7100F280` Staff, `0x7119A84C` Greatsword); repeats while LMB/E is held. It also serves as the charged-cast release trigger, echoing the pending charge hash/sequence/action slot.
- **`0x12346F23` = `ZoneTargetSelectRequest`:** `#1 target_entity_id` = selected entity id (`0801` = `1` clears target); server only locks/clears the requested target and replies `0x12346F2E` `ZoneTargetSelectNotify`. It no longer auto-selects or cycles targets from `ZoneTargetSelectNotify` field 2.
- **Routing result:** Known real skill hashes resolve through `SkillCatalogResolver`/`SkillDefinitionRegistry`; verified tutorial profiles are lookup-only by exact hash; unknown hashes are ignored. Cast `#9` overrides `CurrentTargetEntityId` for a live hostile/friendly NPC, and an unknown or dead explicit target rejects (`TargetNotFound`) instead of auto-selecting another mob. Clicking a skill on cooldown rejects cleanly (`0x1234443B + 0x1234444A`) instead of falling back to basic attack or another hotbar skill.

### 2026-12-16 C2S-Driven Combat Wiring (built from the verified cast payload fields + catalog)

- **Cast payload `#3 skill_hash` drives the cast:** every `0x12344473` cast executes the variant wire hash the client sent (`2 * TLSkill.UID`); `#2 base_skill_hash` is only used for the SkillSet chain/profile lookup. Catalog-hydrated skills now get their timings, MP/cooldown, range, projectile speed and effect id from `skills.json`/`skill_effects.json` (Staff basic attacks: 1600cm range, 3000cm/s projectile, `TimerA` 1444/945/1660).
- **Cast payload `#7 position` (caster) and `#8 target_position` (aim):** when movement is encrypted (`0x12347A62`, `HasPlaintextPosition == false`), `#7` replaces the old anchor-drift estimate for the server position and anchor before range checks, so the fabricated anchor-advance hack is not used for direct casts. On dash casts, `#8` is the client's dash destination: `ApplyDashMovement` uses it (capped at the skill's dash distance) and still projects onto walkable floor when the zone has navmesh coverage. `#9 target_entity_id` keeps the explicit target override.
- **Basic-attack trigger `0x12344457` chain is data-driven for every weapon:** the payload carries only the SkillSet base hash, so the server reads the kPrimeSkill rows from `skill_sets.json` in `combo_index` order (skipping `_Mastery`/`_CP_`/`_Orc_`/`_VMP_`/`_CL_`/`_SE`/`_copy`/`_Gladiator` alternatives) and resolves each stage's `name_key` to `2 * TLSkill skill_id`. Verified Staff chain: `1896723514` (BasicAttack_1) -> `1897384560` (BasicAttack_2) -> `1897646740` (BasicAttack_3) -> `1896723514`. Each basic cast also announces the next variant in `0x12346878` (`ZoneActiveSkillBarNotify`). Greatsword (`1895908316 -> 1896825994 -> 1896694938 -> 1897088176`) and Longbow (`1895103854 -> 1895046634 -> 1894915604`) keep their verified wire profiles. Other chains from the same rows: Crossbow 6 stages (S/D alternating, starts `1895162480 -> 1895051124`), Dagger 6 stages (starts `1894231266 -> 1895628270`), Gauntlet 3 stages (`1881160830 -> 1881159204 -> 1881552424`, `WP_CL_*` alternate rows skipped), Orb 4 stages (`1928713558 -> 1928582504`), Spear 4 stages (`1928596548 -> 1927549424`), Sword 5 stages (`1895879456 -> 1896536758`), Wand 3 stages (`1903850782 -> 1901229826`).
- **Global cooldown:** `SkillExecutionEngine.Resolve` no longer clamps catalog global cooldown to 700ms; it uses `global_cooldown_ms` (400ms for verified skills) with the shared 200ms `CombatMath.CheckToleranceMs` window in `SkillCooldownTracker.IsGlobalCooldownReady`.
- **Hit effect id:** `ZoneSkillHitEffectNotify.effect_id` = `2 *` the `TLEffectProperty.uid` of the skill's primary `Direct_Damage` descriptor (prefer `*_DD_Hero`, then the catalog `primary_effect_key` descriptor, then the first damaging descriptor). Matches the verified Greatsword effect ids (e.g. Stun `1897039624 = 2 * 948519812`, Valiant Brawl `1910778464 = 2 * 955389232`). Skills with no damage descriptors (e.g. `WP_ST_S_WideAreaAttack_Hero_1`) fall back to the variant wire hash. Still TODO: verify a catalog-hydrated effect id on a live hit.
- **Precision Dash in unmapped areas:** when the zone has no floor-grid coverage near the caster (live test area around `-460000, 513000` is ~425km from the nearest `nav_zone_20212.json` cells), the dash now travels the capped distance (`<= maxDashCm`, 1050cm) instead of aborting in place. Mapped areas still refuse blocked or off-mesh paths.
- **Active hotbar skills (all 4 Staff + all 4 Greatsword slots):** every hotbar cast runs the exact variant sent in `#3`, with catalog MP / cooldown / `TimerA` / hit frame (e.g. Staff 1-4: 1936174268 WideAreaAttack 70 MP / 2700 ms, 1925535758 WideAreaDebuff 200 MP / 2025 ms, 1936858852 AoeTeleport 200 MP / 972 ms, 1926583472 MainAttack 80 MP / 1350 ms; Greatsword 1-4: 1912351328 Valiant Brawl 70 MP / 675 ms, 1911937964 Precision Dash 100 MP / 675 ms, 1911735536 Stunning Blow 150 MP / 1350 ms, 1934119240 Counter Attack 120 MP / 2025 ms). Verified Greatsword effect ids stay `1910778464`, `1882443436`, `1897039624`, `1881267626` (Counter Attack now matches the verified profile; it was `1881660954` in the registry).
- **Ground-targeted (target-area) skills (2026-12-16):** rows with `valid_range_key` containing `TargetAreaRange` AND a positional `target_base` (`kPos`/`kNonFighterTargetPos`) or a real `Call_Area`/`Aoe_Anchored` descriptor with `area_cm > 0` cast at the client's `#8 target_position` ground point: `SkillAreaSpec.GroundTargeted` Circle (radius = max descriptor `area_cm`, e.g. 300cm for Staff WideAreaAttack/WideAreaDebuff, default 350, max 6 targets), `0x12344474 #8 PositionOnly` = ground aim, `#9 OwnerOrFlag = 1`, horizontal (2D) range check to the ground point (cursor Z differs from terrain Z), hits = `SkillAreaResolver.ResolveTargetsAtPoint`. Melee `TargetAreaRange_Melee`, `CastDualRange_*`, projectiles without `Call_Area` and target-centered rows stay on the normal target path. This fixes Staff kButton01/kButton02 ground placement (previously snapped to the mob). TODO: verify `#8/#9` ground fields against a retail target-area capture.
- **Descriptor-less catalog rows (2026-12-16):** `SkillCatalogResolver.TryResolveEffect` borrows effect descriptors when a row has zero descriptors: first the `base_effect_key` link, then the closest `_`-prefix ancestor `name_key` with descriptors (e.g. `WP_ST_S_WideAreaAttack_Hero_1` → `WP_ST_S_WideAreaAttack_Hero`, `WP_ST_S_WideAreaAttack`), then a same-stem sibling where BOTH rows end in an exact variant tail (digits, `Hero`, `traitN`, `AddN`, `SP`, `Rare`/`Legend`/`Special`/`Mastery`) and the sibling has a damaging `Direct_Damage` descriptor (e.g. `WP_ST_S_CP_BasicAttack_2` → `WP_ST_S_CP_BasicAttack_1`; words like `MoveSkillEvasion`, `AddShot` or `Bomb` are not variant tails, so unrelated families like Taunt/Heal are never borrowed). Cached per skill id. Staff kButton01 now resolves `EffectId 1934178594 = 2 * uid 967089297` (`WP_ST_S_WideAreaAttack_DD_Hero`) instead of falling back to the variant hash. TODO: confirm borrowed descriptors and EffectId on live hits; rows without any donor still use the variant hash as EffectId.
- **Auto-attack triggers vs hotbar skills (2026-12-16):** `0x12344457` (`ZoneSkillTriggerRequest`, basic-attack base hash) is a client auto-attack trigger. It must never replace a non-basic skill mid-cast: accepting a hotbar skill sets `WorldSessionState.AutoAttackBlockedUntilUtc = now + max(TimerA, AnimationLockMs)` and both basic-attack entry points ignore basics until that time via `WorldSessionState.IsAutoAttackSuppressed(now)`: idle `0x12344457` triggers in `HandleSkillTrigger` (also needing `HasPendingDirectHits` false, action lock passed, ≥550ms since `LastSkillCastUtc`) and full 57B `0x12344473` basic casts in `HandleSkillCast`. The block clears on respawn/zone reset, player death and combat-stance toggle. A hotbar skill press also cancels an active basic-attack swing immediately (`canCancelAutoAttack` no longer has the 100ms gate), so a skill click is not rejected into auto attack by the swing animation lock. Live evidence: client kept sending `0x12344457` triggers during Staff cast windows; server previously fired basics ~550ms+ after skill start while `TimerA` was still 2025–2700ms.
- **Damage-over-time ticks (2026-12-16):** a landed hit whose hydrated `SkillDefinition.Effects` contains `DamageOverTime` (built from `Continuous_Damage` descriptors, e.g. Staff kButton02 Frost Smokescreen) schedules one tick per second for the descriptor duration (default 4000 ms → 4 ticks). Ticks are `PendingPlayerSkillImpact.IsDotTick = true`: no `ExecSync`, no cast/CC effects, do not block new casts / auto attacks / cast-end (`HasPendingDirectHits`), refresh instead of stacking per skill+target, use `EffectId = 2 * DoT descriptor uid` when found, and damage = `potency * 100` (min 20). A DoT tick never emits `ZoneSkillCooldownNotifyS2C`, never sets `IsCritical`, and a tick kill sends no `EmitCastCompletePackets`/target reset/action unlock so it cannot end a cast started after the DoT landed. TODO: verify tick damage scaling and DoT EffectId against a retail capture.
- **Serial multi-hit skills (2026-12-16):** a skill whose descriptors contain numbered `Call_Child` entries (`...CallChild1..N`, data scan finds only Staff Firecombo `WP_ST_S_Firecombo` with 10) queues `1 + N` hits staggered by `CombatMath.MultiHitStaggerMs` (110 ms), one per bomb. TODO: verify hit count and spacing live.
- **Melee skill areas from `skills.json`:** hydrated melee skills form a cone only when the row has `cone_angle_deg` (Greatsword basics 300cm/160deg, Valiant Brawl 250cm/180deg, max 3 targets). Bare `area_range_cm` without a cone (often just the attack range on Dagger/Gauntlet/Spear/Sword basics) stays single-target; Greatsword/Spear/Sword active skills without cone data keep the default 450cm/150deg cleave, and Counter Attack uses the verified 250cm circle. Defense actions stay single-target/block. TODO: NPC burn/stat-debuff ticks from `DamageOverTime`/`DefenseDown` descriptors (e.g. `WideAreaDebuffAttack_Hero` burn) are not applied yet; on-hit stun/bind/silence effects are applied.
- **All 10 weapons, all active skills:** the dynamic bar (`0x12346878`) and the C2S cast path now resolve every weapon's prime, kButton01-04 and kDefenseAction rows to real catalog variants for Greatsword, Longbow, Crossbow, Dagger, Gauntlet, Orb, Spear, Staff, Sword and Wand. All 40 hotbar buttons cast their exact `#3` variant with catalog MP, cooldown, `TimerA`, hit frame and `EffectId`; Q defense costs the catalog 35 stamina and 0 MP. All active `skill_sets.json` rows in each weapon (kButton01-12 + prime + defense, including prefix/renamed keys) resolve to catalog variants except `SkillSet_WP_ST_S_GlobalCoolDownBuff` (Staff kButton08), which has no `skills.json` row (`WP_ST_S_GlobalCoolDownUp` looks similar but is unverified).
- **SkillSet key matching:** `SkillCatalogResolver.EnumerateSkillKeyCandidates` maps SkillSet `skill_id_key` variants to `skills.json` `name_key`: strips the `SkillSet_` prefix (Crossbow RapidShot/Step, Orb OrbSummon, Wand CurseBurst, Bow/Wand/Orb/Spear extras), maps `WP_GT_Passive_X` -> `WP_GT_X` (Gauntlet passives), and maps Crossbow `WP_CR_S_X` / `WP_CR_D_X` -> `WP_CR_CR_S_X` / `WP_CR_CR_D_X` or `WP_CR_X` (GhostWalk, WeakPointShot). Used by the loader alias map, `ResolveVariantWireHash`, registry hydration and the LMB chain builder.
- **Weapon name and slot matching:** registry `NormalizeWeaponName` no longer classifies Crossbow as Longbow (`Contains("BO")` bug), so `GetWeaponSkills("Crossbow")` and crossbow hydrated skills map correctly. `ResolveWeaponSlotForType` compares canonical weapon names exactly first, so Sword skills no longer match a Greatsword slot and Bow skills no longer match a Crossbow slot.
- **Friendly self-cast skills:** catalog rows with `target_relation = kFriendly`/`kParty` and `target_base` in `kCaster`/`kTarget`/`kNonFighterTargetPos` (or `effect_type = heal`) cast without a hostile target, never schedule NPC hits, and apply their effects at cast: Crossbow Step (kButton02), Dagger Poison Enchant (kButton03), Orb Phasing (kButton04), Wand Heal (kButton03, heals the caster), plus off-bar buffs. A friendly-tagged skill that carries a `Direct_Damage` descriptor with positive potency is NOT self-cast; it still targets and hits NPCs (e.g. Sword Buff Attack kButton03, Sword Shield Throw, Bow Double Shot, Bow Siege Mode, Crossbow Elemental Bolt, Dagger Shadow Chaser, Staff Mana Range Up, Wand Heal All/Heal Field, which heal the caster and hit the target). Gauntlet Battle Trance (kButton12) stays self-cast because its only `Continuous_Damage` descriptor is a stored-damage pool, not a cast hit. Hybrid heal skills (`effect_type = heal` with a damage component: Wand Heal All/Heal Field) still cast when no hostile target is found: they fall back to self-cast, heal the caster, and queue no hit. `SkillTemplateEntity.TargetRelation` is loaded from `skills.json` as `[NotMapped]` (legacy Postgres schema unchanged). Cast-effect application now always runs catalog buff descriptors and skips only the heal when the registry already applied `HpHeal`, so self-buffs are not dropped and heals are not doubled. TODO: blink/teleport displacement for Orb Phasing and Staff AoeTeleport is not simulated.
- **Instant skills:** rows with 0 cast/hit/timer (Crossbow Step, Dagger Spin Attack, Spear Dash Attack, Orb Phasing, Gauntlet Move/Bulldozer, etc.) use the existing fallback `TimerA`/animation lock (900/800 ms) and a 200 ms hit frame when they deal damage. TODO: verify these fallback timings against a live capture.
- **Tests:** `tests/LibertyCore.World.Tests` adds Test 57 (Staff chain, 400ms GCD tolerance, effect id = 2*uid, `#7` position sync, `#8` dash destination, unmapped dash), Test 58 (Staff & Greatsword hotbar 1-4 casts with MP / `TimerA` / effect id, cooldown reject, Greatsword Slash I + Valiant Brawl cleave, Precision Dash `#8` destination, Stun on hit), and Test 59 (all 10 weapons: dynamic bar with real variants, active skill row resolution, LMB chain first/second stage + next-variant announce, all 4 hotbar casts with catalog MP / `EffectId` / self-cast handling including Wand Heal, cooldown reject, Q defense stamina/MP, canonical weapon-slot matching), and updates Test 48 (Staff bar announces next chain variant) and Test 55 (unmapped encrypted dash moves 720cm with `DashMotion`).

### 2026-12-16 Zone SRP-6a / RC4 C2S Transport Decryption (implemented)

- **Zone SRP secret:** `0x12347F78` `ZoneEnterRequest.Ticket.TransferTicket` GUID string is the SRP secret (not `PlatformLoginSession.SessionSecret`). `ClientTransportCrypto.ServerHandshake` performs SRP-6a (`B = k*v + g^b mod N`) with the client's base64 `A` blob, and `DeriveKey` produces the 64-byte RC4 key from the shared secret (LE pad/strip, parity split, SHA-256 H1/H2 interleave).
- **Transport decrypt:** `WorldTcpServerEngine.DecryptClientFrame` applies the session's `Rc4State` continuously to post-handshake non-empty C2S payloads, skips empty frames and plaintext `ZoneEnterRequest`, and handles sliced payload buffers. A new `ZoneEnterRequest` resets the cipher state before the next handshake.

### 12:43–12:55 PM Combat Animation, AI Range, Tutorial No-Respawn, & MaxMP HUD Sync (`tcp_11000_20261206_124341.log` vs `231357.pcapng`)

- **EF Core `GetSkillTemplatesByIdsAsync` Fix:** `PostgresGameDataRepository` switched `.Where(x => ids.Contains(x.SkillId))` from `int[]` to `List<int>` so EF Core on .NET 11 translates `Contains` to SQL instead of throwing `LINQ query parameter expression` warnings under `MemoryExtensions.Contains`.
- **NPC Aggro/Melee Range, Floor `Z` Clamping & Move-Away Tracking (`WorldSimulationEngine` & `WorldPacketRouter`):**
  - Removed anchor-teleporting (`AdvanceCombatAnchorTowardNpc` on `0x12346F23` target lock and `Anchor = Home` on kill); `Clear=True` on `0x12346F23` now clears both `CurrentTargetEntityId` and `PrimaryCombatNpcEntityId`.
  - Replaced flat `npc.Z = refZ` assignment with smooth inverse-distance-weighted floor `Z` interpolation across PostgreSQL `static_npc_spawns` clamped to `>= MathF.Min(npc.HomeZ, terrainFloorZ, validPlayerZ) - 50f`, preventing cave-ramp monsters from sinking below terrain.
  - Required `<= 12m` (`1200 cm`) distance for initial aggro (unless already damaged), capped pursuit within a `14m` (`1400 cm`) cave-room leash from `Home` with smooth `StepNpcReturnHome` return, tightened both wind-up resolution and attack initiation to strict `<= 300 cm`, and backed `session.Anchor` away (`165 cm/step` after `>= 3` consecutive `0x12347A62` packets without casts) so running away breaks melee contact cleanly even while `[C2S] 0x12347A62` is encrypted.
  - Disabled automatic `35s` respawn for killed mobs in tutorial encounters (`ZoneId` `20202` / `20212`).
- **Movement Prediction, Multi-Mob Aggro, `450/450` MP Scaling & Skill Montage Timing (`133408.log` & `231357.pcapng`):**
  - Removed authoritative `[S2C] 0x12347A78` / `0x12347A7A` / `0x12347A68` position-echo back to the owning client on normal movement updates. Confirmed via `135442.log` (`+11128ms`, `60B`) and `231357.pcapng` that `ZoneEntityCombatStateNotify` (`0x12344474`) **requires** non-zero `#7 Transform` and `#8 PositionOnly` on every cast—omitting `#7` causes UE4 to deserialize `(0, 0, 0)` and teleport the caster to world origin—so `#7` and `#8` are always populated with valid tracked caster/target coordinates (guarded against `(0, 0, 0)`).
  - Increased encrypted `0x12347A62` move tracking credit to `320 cm/tick` (`15000 cm` max) with `AdvanceAnchorAlongExploration` (out-of-combat cave progression) and `HandleTargetSelect` anchor advance so approaching/selecting the second `<The Arkeum Legion> Wraith Arbiter` (`26512610`) stays within range; added immediate hit-aggro `0x12346F2E` + `0x1234446C` broadcasts in `StepPendingPlayerHits` and removed `!HasDiedOnce` gating on proximity aggro.
  - Verified PostgreSQL `skill_templates` (`mana_cost=0` for tutorial IDs; `>500` normalized `/10`) and aligned `Level <= 1` `MaxMp` to the client's `450/450` HUD pool with proportional MP costs (`8..38` MP per cast) and per-skill cooldown checks (`53B` falls back cleanly to LMB combo when `1911937964` is on cooldown).
  - Sequenced `ZoneEntityCombatStateNotify` (`0x12344474`) -> `ZonePlayerStatsUpdate` (`0x12346E77`) -> `ZoneActorStateNotify` (`0x12344A7B`, `1881241310u` on actives) -> `ZoneSkillExecSyncNotify` (`0x1234446E` mid-windup at `ImpactDelayMs / 2`) -> `ZoneSkillHitEffectNotify` (`0x12344A7F` at impact), matching `231357.pcapng` (`[1254]->[1258]->[1260]`, `[2073]->[2076]`).
- **Action-Mode `LMB`/`RMB` Skills & Local `Y` Swap Handling (`131835.log` & `124341.log`):**
  - Mapped `[C2S] 0x12344473` `53B` (`231357.pcapng [642]`) to active-weapon `PrimaryRmbSkillProfile` / `SecondaryRmbSkillProfile` and `54B` to the active weapon's LMB basic attack chain (`GreatswordLmbProfiles` / `DaggerLmbProfiles`), projected forward aim `400 cm` along `casterHeading` + emitted `0x1234446E` when swinging without a target (`Target == 0`), and routed local `[C2S] 0x12347D81` (`3–4B`, observed `6x` on `Y` key in `124341.log` and `2x` in `131835.log`, marked `// TODO: Unverified wire field`) post-cutscene alongside live `0x12344436` to `HandleWeaponSwap`.
- **Skill Animations (`0x12344474` + `0x1234446E` + Cast Duration):**
  - Stopped premature `0x1234443B + 0x1234444A` cancellation at `ImpactDelayMs + 140ms` (`~280ms`) and between back-to-back skill presses (`closePreviousCast`), aligned `TimerA`/`TimerB` (`606..2024 ms` / `1350 ms`) with `231357.pcapng`, and emitted `0x1234446E` (`ZoneSkillExecSyncNotify`) at impact alongside `0x12344A7F`.
- **MaxMP (`Stat 28 = 3000`) & Secondary Weapon / Bow Support:**
  - Included `StatId = 28` (`MaxMp = session.MaxMp`) and `StatId = 200` (`MaxStamina`) in `0x12346E77` (`BuildStatsDeltaVitalsA/C`, `HandleSkillCast`, `StepSessionVitalsRegen`) and `0x12344437` (`BuildWeaponSwapStatsReply`) so the client HUD retains `MaxMp = 3000` across map loads and weapon swaps rather than falling back to Level-1 `450/450`.
  - Extended `ResolveEffectiveSkillSpec` to map `Bow`/`Longbow`/`Crossbow`/`Staff`/`Wand` `weapon_type` to `WeaponSlot = 1`, extended ranged off-hand profiles to `RangeCm = 1450`, and updated `BuildActiveSkillBar` (`0x12346878`) to omit only the inactive auto-attack base entry matching `231357.pcapng` (`[87]`/`[1249]`).
- **Newly Observed `[C2S]` Opcodes (`124341.log`):** Logged `[C2S] 0x12347D85` (`118–119B` encrypted, observed twice at `+610s`) cleanly as `// TODO: Unverified wire field` (while `[C2S] 0x12344436` `0B` remains the verified Weapon Swap request from `231357.pcapng`).

### ESC Menu: Escape, Return to Character Selection, and Skills Menu (`captures/tcp_10000-11000-11003_live_20261213_121929.pcapng`)

- **ESC -> Escape (`[268]..[305]`):**
  - `[C2S] 0x12344434` (`15B` encrypted payload, `23B` total frame) initiates the Escape safe-point channel.
  - `[S2C]` immediately responds with:
    1. `0x12344474` (`ZoneEntityCombatStateNotify`: `StateHash=1892850994u`, `TimerA=21000` (`10.5s` channel * 2), `TimerB=2000`, `AliveFlag=1`, `OwnerOrFlag=1`).
    2. `0x12346F72` (`ZoneTutorialFeatureUnlockNotify`: `FeatureId=30`, `DurationMs=1800000`, `RemainingMs=1800000` — 15m Escape cooldown).
    3. `0x12344435` (`0B` ack).
    4. `0x12344A7B` (`StateHash=1892989188u`, `SlotType=50`) + `0x12346F66` (`0B` movement lock during channel).
  - After the `10.5s` channel completes (`[287]..[290]`): `[S2C] 0x12344A7B` (`StateHash=1804019852u`) + `0x12347A6C` (`ZoneEscapeWarpNotify`: `#1 destination`, `#2/#3 zone_guid`, `#5=13`, `#7=1`) + `0x12344432` (`0B` teleport trigger) + `0x12344A7C` (remove cast state).
  - `[C2S] 0x12347A6D` (`0B` warp ack, `[291]`) -> `[S2C] 0x12347A79` (`ZoneEscapePositionConfirm`: `#1 { #1 position }`) + `0x12344A7C` + `0x12346F66 (#2=1)` (input unlock) + `0x12344474` (`StateHash=1893596776u` arrival animation).
- **Skills Menu (`K`, `[322]..[323]`):**
  - `[C2S] 0x1234686D` (`4B` encrypted payload, `12B` frame) queries/syncs Skills Menu state -> `[S2C] 0x1234686E` (`ZoneSkillMenuSyncResponse`, `#2 sync_state = A6 01` in open world / `A2 01` in tutorial).
- **ESC -> Return to Character Selection (`[332]..[360]`):**
  - `[C2S] 0x12347F60` (`0B` request, `[332]`) -> `[S2C] 0x12347F61` (`0B` ack, `[333]`) -> `[S2C]` cleanup (`0x12344A7C` actor state removals + `0x12346F7D` entity despawns) -> `[S2C] 0x12347F64` (`ZoneReturnToCharSelectNotify`: `#1 GateWorldTransferTicket { transfer_ticket = UUID, unknown_field_2 = 10936 }`, `[348]`).
  - Client immediately disconnects from `:11000` and reconnects to Gate `:10000` (`0x1234F65D/5E` -> `0x1234F661/58` -> `0x1234F635/36` -> `0x1234F628/29` -> `0x1234F65A/5B` Character List).
- **Tutorial Ground Shimmer / LevelSequence Start vs Stop (`231357.pcapng` & `110200.pcapng`):**
  - `[S2C] 0x12344453` (`ZoneLevelSequenceStartNotify`: `#1 sequence_name`, `#2 elapsed_ms`, `#3 GateTimestamp start_time`) **starts** client LevelSequence/VFX trails: `CS_FI_FD_NightmareBaseLight_Wall` on Zone `20202` entry (`[103]/[104]`), **`CS_FI_FD_NightmareGuide`** (ground shimmer pathing trail) immediately after Boss 1 (`2020018`) defeat (`[263]/[285]`), and `CS_FI_FD_NightmareThunder` / `CS_FI_FD_NightmareThunder_Low` after Boss 2 (`2020020`) defeat (`[614..615]/[685..686]`).
  - `[S2C] 0x12344454` (`ZoneLevelSequenceStopNotify` / `ZoneAudioCueNotify`: `#1 sequence_name`) **stops** a running LevelSequence (e.g., `CS_FI_FD_NightmareBaseLight_Wall` when FogWall `8247672` clears at `[802]/[930]`, `CS_FI_FD_NightmareThunder*` after thunder cue, and `CS_FI_FD_NightmareGuide` on Boss 4 cutscene).

### Combat Mechanics: `Q` Block Stamina, MP Costs, Range Validation & Auto-Weapon Swap (`231357.pcapng` & `122600.log`)

- **`Q` Defense / Block (`[C2S] 0x12344473` `70–71B` -> `1936926228u`) & Weapon-Specific `kDefenseAction` Bindings:**
  - Verified in `231357.pcapng` (`[131]`, `[209]`, `[681]..[697]`, `[890]..[913]`, `[1249]`): `0x12346878` `#2.#6 = 6` marks a skill as locked due to equipped weapon mismatch (`"Skill cannot be used due to currently equipped weapon"`). Setting `#6 = 6` on `1926432504u` while wielding Longbow (`ActiveWeaponSlot = 1`) caused UE4 to reject `Q` locally.
  - Per-weapon `kDefenseAction` base wire `SkillId`s (`2 * defense_complex_guid`) extracted from `ClientXml/SkillSet/Weapon_*.json` & PostgreSQL `skill_sets`:
    - **Greatsword (`Weapon_Sword2h`, item `20084002`):** base `1926432504u` (`963216252 * 2`, `CM_SW2_CounterMove_ActionSkill_Slot_Hero`, Iron Point Parry), verified live variant `1936926228u`.
    - **Longbow (`Weapon_Bow`, item `20024002`):** base `1926003110u` (`963001555 * 2`, `CM_BO_CounterMove_ActionSkill_Slot_Hero`, Overtaker), active variant `// TODO: Unverified wire field` (awaits live capture).
    - **Other Weapons (`skill_sets` `kDefenseAction`):** Crossbow `1926919784u`, Dagger `1926395150u`, Sword `1926960256u`, Staff `1924210320u`, Wand `1925347310u`, Spear `1926644064u`, Orb `1959923632u`, Gauntlet `1881520210u`.
  - `WorldPacketRouter.BuildActiveSkillBar` resolves the active weapon's `kDefenseAction` binding via `skill_sets`, emits compact 10-entry hotbar `0x12346878` updates on manual (`0x12344436`/`0x12347D81`) and auto weapon swaps (matching `231357.pcapng` `[209]`/`[1249]` `138–154B`), keeps the active bound `Q` defense skill unlocked (`UnknownField6 = 0`), and `HandleSkillCast` auto-swaps `ActiveWeaponSlot -> 0` when casting Greatsword's `1936926228u` while holding Longbow.
  - **Hotbar Cooldowns (`0x12346F72`, live `tcp_11000_20261215_230658.log`/`230948.log` + `231357.pcapng` `[249]`, `[308]`, `[322]`, `[557]`, `[570]`, `[647]`):** Emitted immediately after `0x12344474` on cast start with `FeatureId`s bound to quick-slot positions: `118`=`Q` Block; equipped slot 0 `kButton01..04` (quick slots 1-4) = `120/122/124/128`; equipped slot 1 `kButton01..04` (quick slots 5-8) = `140/142/148/152` (`// TODO: Unverified` — slot-1 ascending order is inferred from quick-slot order and the capture's skill-to-feature pairings; confirm ring positions visually in client). `DurationMs`/`RemainingMs` carry the skill's resolved cooldown (`2x` real ms). Timers are resolved from the skill's owning equipped slot (so inactive-weapon casts still ring their own slot; skills outside the 8 hotbar slots emit no ring), preserved with live remaining durations across weapon swaps (`BuildFeatureCooldownSnapshot`), and enforced server-side alongside a `400ms` global cooldown (`GlobalCooldownUntilUtc`).
  - **Smooth Montage & Hit Timing:** `HandleSkillCast` schedules `0x12344A7F` impacts at `>= 200ms` and lets `PendingCastEndAtUtc` (`520–1150ms` across `TimerA`) finish before removing the `1881241310` montage and sending `0x1234443B`/`0x1234444A` (`Flag2 = 0`), without emitting redundant `0x12347A7B` stops on hits. Local 0B client notifies `0x12347A4F` and `0x12347A4C` (`// TODO: Unverified wire field`) are acknowledged cleanly.
  - Consumes **`60` Stamina** (updated via `0x12346E77 #1.#26 CurrentStamina`, `200 -> 130 -> 120 -> 60`), activates `0x12344474` (`StateHash=1936926228u`, `TimerA=4000`, `TimerB=2000`, `AliveFlag=1`, `OwnerOrFlag=1`), emits `0x12346F72` cooldowns (`118` @ `2000ms` + `8000, 8002, 8004, 8006` @ `1000ms`), and parries incoming monster hits (`0x12344A7F` `EffectId=1909076552u`, `SkillHash=1909207624u`, `HitCount=14`, `AppliedDamage=0`).
  - Stamina regenerates in `WorldSimulationEngine.StepSessionVitalsRegen` (`+12` per `500ms` tick up to `MaxStamina=200`) and rejects `Q` casts when `CurrentStamina < 60`.
- **Auto-Weapon Swap on Secondary Skill Cast (`[2133..2135]`, `[2227..2229]`, `[2244..2246]`):**
  - Alongside manual `[C2S] 0x12344436`, casting a skill whose `weapon_type` / `WeaponSlot` belongs to the inactive weapon automatically switches `ActiveWeaponSlot` (`0 <-> 1`), resets `AutoAttackComboStep`, and emits `[S2C(LZ4)] 0x12346878 + 0x12346F72 + 0x12344437` before `0x12344474`.
  - Rejected requests emit `0x12344437` `#2 status_code = 2` (observed at `[2386]` / `[2409]` `len=2`; `// TODO: Unverified wire field`) alongside `0x1234443B + 0x1234444A + 0x12346E77`.
- **MP Cost Enforcement & `skill_templates` Integration (`CurrentMp` `#24`):**
  - `WorldPacketRouter` loads `skill_templates` (`mana_cost`, `range_cm`, `cooldown_ms`, `weapon_type`) from PostgreSQL via `IGameDataRepository.GetSkillTemplatesByIdsAsync`, falling back to live-verified `231357.pcapng` MP costs (`30..254 MP` for hotbar actives; `0 MP` for LMB/`Q` block) when DB template columns are `0`.
  - Rejects skill casts when `CurrentMp < MpCost`; otherwise deducts `MpCost` and broadcasts `0x12346E77` (`CurrentMp` `#24`, `CurrentStamina` `#26`, `LevelSummary`).
- **3D Skill Range Validation (`Vector3.Distance`):**
  - Normalizes `skill_templates.range_cm` (multiplying `1..50` meter values by `100` to Unreal `cm`; default melee `320–350 cm`, gap-closers `1450 cm`), checks `Vector3.Distance(casterPos, targetPos) <= rangeCm + 150f` tolerance, and rejects out-of-range casts before deducting MP/stamina or scheduling damage. When `[C2S] 0x12347A62` is encrypted (`!HasPlaintextPosition`), `Anchor` advances only up to `EncryptedMoveCreditCm` earned from incoming `0x12347A62` movement packets.

### Weapon Swap & Dual-Weapon Combo Chains (`port11000_unpacked.json` `[612]`, `[1247]..[1268]`)

- **`[C2S] 0x12344436` (`0B`) — Weapon Swap Request (`ZoneWeaponSwapRequestC2S`):**
  - Observed live right after `45_Tutorial_FI_WeaponSwap_00` (`[1247]`, `[2379]`, `[2406]`) and confirmed absent during initial spawn.
  - Live server responds immediately with an LZ4 batch (`0x12343987`) containing:
    1. `0x12346878` (`ZoneActiveSkillBarNotify`): Flips `#3 = 1` active auto-attack between Weapon 1 **Greatsword** (`1897506892u`, variant `1895908316u`) and Weapon 2 **Daggers** (`1895118858u`, variant `1895103854u`).
    2. `0x12346F72` (`ZoneTutorialFeatureUnlockNotify`): Feature IDs `[148, 152, 142, 140, 120, 124, 122, 128]`.
    3. `0x12344437` (`ZoneReadyStatsReply`): Weapon-slot stat summary (`MaxHp=5562`, `HpRegen=404900`, Stat `5/7/10/12/16/208`, `LevelSummary`), setting `Flag6 = 2` (`CP=3344`, Tier `5`) for Greatsword or `Flag5 = 2` (`CP=804`, Tier `3`) for Daggers.
- **LMB Combo Chains & `0x12346878` Variant Stepping (`231357.pcapng` `[623]..[840]`):**
  - **Retail `AttackSpeed` / `ActionSpeed` Stat Encoding (`0x12347F79 #47`):** `StatId = 10` (`BonusA=1350, TotalValue=1350`, matching `0x12344474.TimerB = 1350` ms), `StatId = 12` (`BonusA=770, BonusB=34, TotalValue=804`), `StatId = 282` (`MoveSpeed`, `BonusB=600, TotalValue=600`). `0x12344474.AliveFlag` (`#20`) is `0` on all normal casts and `1` only on `Q` defense block (`1936926228`, `TimerA=4000, TimerB=2000`).
  - **Greatsword (`ActiveWeaponSlot = 0`):** 4-hit chain `1895908316 -> 1896825994 -> 1896694938 -> 1897088176` (`0x12346878` orders `kPrimeSkill` `1897506892` `#3=1` at entry index `0` (`LMB` slot), followed by `kButton01..04` at indices `1..4` and `kDefenseAction` `Q` block; `54B`/`56B`/`57B` `[C2S] 0x12344473` triggers LMB basic attack per `[707]..[831]`, while `53B` `0x12344473` / idle `6B` `0x12344457` triggers RMB active signature; `Q` block `[684]` and idle pause `>2600 ms` reset `ComboIndex` to `0`):
    - Hit 0 (`1895908316`): `TimerA=1398, TimerB=1350, HitTimeMs=520`, hit confirm `+173..270 ms`, next swing Δ = `852–880 ms`.
    - Hit 1 (`1896825994`): `TimerA=1398, TimerB=1350, HitTimeMs=438`, hit confirm `+133 ms`, next swing Δ = `984–1011 ms`.
    - Hit 2 (`1896694938`): `TimerA=1200, TimerB=1350, HitTimeMs=800`, hit confirm `+267 ms`, next swing Δ = `838 ms`.
    - Hit 3 (`1897088176`): `TimerA=1398, TimerB=1350, HitTimeMs=520`, hit confirm `+138 ms`, post-combo reset pause Δ = `870 ms`.
  - **Active Skill Cast Deltas & Animation Lock (`200 ms` input-buffer tail):** `1912351328` (`TimerA=674, HitTimeMs=198`, next cast `445 ms`), `1911735536` (`TimerA=1350, HitTimeMs=444`, next cast `727 ms`), `1934119240` (`TimerA=2024, HitTimeMs=1106`, next cast `1011 ms`), `1924544902` (`TimerA=2024, HitTimeMs=1014`, next cast `1027 ms`). Spam clicks during the active animation lock are silently ignored (never emitting premature `0x1234443B`/`0x1234444A` cancel packets); `Q` block cancels active swings (`[676]`, `25.7 ms`).
  - **Post-First-Boss-Kill Locomotion Unlock (`231357.pcapng` `[350..360]`):** Immediately upon defeating `2020018`, `CombatAndSkillEngine` clears active cast montage `1881241310u` (`0x12344A7C`) + emits `0x1234443B` (`Flag2=0`) + `0x1234444A` (`Flag2=0`) + `0x12346F66` (`#2=1`), and `TutorialDirector` emits `2_Tutorial_FI_Move_00`, `0x12347A3B`, `0x12346F66 #2=1`, root-state removals (`1891494238u`/`1901294888u`), `0x12346F72`, and `0x12344437` before the client resumes `[C2S] 0x12347A62` WASD movement (`[357]`).
  - **Daggers (`ActiveWeaponSlot = 1`):** 3-hit chain `1895103854 -> 1895046634 -> 1894915604` (`eff = 1894972782 / 1891463244 / 1891332288`; `0x12346878` updates `1895118858` `#3=1` after each strike).
  - **Hex-Exact `LMB` vs `RMB` Parity & Strict Cooldown Isolation (`Test 11`):** `0x12341E6B` (`216B`), `0x12346F5E` (`63B`), and `0x1234687B` (`17B`) match `231357.pcapng` byte-for-byte, `0x1234683A` (`354B`) matches layout, and `0x12346878` places Greatsword `kPrimeSkill` (`1897506892 -> 1895908316`, `#3=1, #6=0`) at index `0` (`LMB`) and `Valiant Brawl` (`1897769536 -> 1912351328`, `#3=0, #6=0`) at index `1` (`RMB`). `WorldPacketRouter` never falls back from `RMB` (`0x12344457` `6B` / `0x12344473` `53B`) to `LMB` basic attack when `RMB` skills are on cooldown (client Classic Mode maps `RMB` to auto-attack and `LMB` to select target; press `V` in-game for Action Mode where `LMB` sends `0x12344473`).

### 1:22 AM Corrupted `0x12344474` / Missing `0x12344A7B` Controller State Fix (`captures/tcp_11000_20261206_012138.log` vs `231357.pcapng`)

- **Root Cause Found in `01:21:38` Stream Diff:**
  - `EmitPostSpawnUnlock` emitted `BuildActorControllerState` (`EntityId=1883608798`) using **`0x12344474` (`ZoneEntityCombatStateNotifyS2C`)** immediately after the real `0x12344474`, corrupting the player's entity combat/world state while omitting the live `0x12344A7B` (`ZoneActorStateNotify`) controller sequence (`1883608798`, `1883534806`, `1881173758`, `1885058872`, `1905248100`, `1901294888`, `1961149528`, `1961495230`, all `LifeMode=2`).
  - Also updated `0x12347A7D.instance_guid` / `0x12346F78.map_instance_id` to use a 64-bit zone instance GUID distinct from `EntityId`, and aligned `0x12344A7D`/`0x12344A7A` fields (`1890816116`, `1883457472`) with `231357.pcapng`.

### 1:03 AM Case A Input Lock & Map-Load Sequencing Fix (`captures/tcp_11000_20261206_010321.log` vs `231357.pcapng`)

- **Verdict — Case A (Client Input Locked Before Any `[C2S]` Movement):**
  - `tcp_11000_20261206_010321.log` captured `110` `[C2S]` and `114` `[S2C]` frames over `151.3s`. After `+1716ms` (`0x12347569/76`), **zero** `[C2S] 0x12347A62` movement packets were emitted — only keep-alives (`0x12344C78/79`, `0x12347F73/74`).
- **Root Cause Observed in `tcp_11000_20261206_010321.log`:**
  1. **Premature `setupBatch` + `unlockBatch` Before UE4 Level Load Completed (`[C2S] 0x12347A7E`):** Our server emitted `setupBatch` (`0x12346F78` `ZonePlayerAppearanceNotify`, `0x12346E77` `5562/3000` vitals, `0x12346F66 #2=1`) at `+182ms` and `unlockBatch` (`0x12344474`, `0x12346F73`, `0x12347A3B`, `0x12346F66 #2=1`) at `+232ms`, **more than `1.1s` before UE4 finished loading `Volume_Tutorial_TalkingIsland` (`[C2S] 0x12347A7E` at `+1373ms`)**. When `+1373ms` `0x12347A7E` arrived, `WorldPacketRouter` sent only `0x12346F70 (0B)`, leaving the newly loaded map with default Level-1 HUD vitals (`1250/1250`, `450/450`) and the fixed overhead map camera.
  2. **Missing `0x12346F21` (`ZonePlayerEntityReadyNotify`) & `0x12346F78` Fields `#38`/`#50`:** Live `S2C` emits `0x12346F21 (#3=entity_id)` right after `0x12346F78` (with `#38={1:1}` and `#50=[{},{1:1}]`) in response to `[C2S] 0x12347A7E`, then emits `unlockBatch` (`0x12344474`, `0x12344A7B/D/A`, `0x12346F73`, `0x12347A3B`, `0x12346F66 #2=1`, `0x12346F72 [148..118], [122]`) only after `[C2S] 0x12347A7F` post-`0x12347A7E`.
- **Fix Implemented:** `HandleZoneEnterAsync` now emits only `0x12347F6F` + `spawnBatch` (`0x12347A7D`), `HandleMapEnterAck` (`0x12347A7E`) emits `setupBatch` + `0x12346F21`, and `HandleMapLoadedAck` (`0x12347A7F`) defers `EmitPostSpawnUnlock` until `MapEnterAcked == true`.

### 12:52–12:55 AM Movement Speed, Actor States & Post-Spawn Readiness Unlock Diff (`tcp_10000_20261206_005105.log` vs `231357.pcapng`)

- **Why `tcp_11000_*.log` Was Missing on the `00:51` Run:**
  - `src/LibertyCore.Gateway/appsettings.json` and `src/LibertyCore.World/appsettings.json` listed `"DirectClientPorts": [ 11000, 11003 ]` bound on `127.0.0.1:11000/11003`, which shadowed `LibertyCore.PacketLogger`'s `0.0.0.0:11000` forwarding socket so `TL.exe` bypassed `PacketLogger`. Cleared `"DirectClientPorts": []` in both configs so client traffic routes through `PacketLogger` (`11000` -> `11100`, `11003` -> `11103`).
- **Tutorial-Mode Actor State `1890514916` (slot `14`) Blocks Open-World Interaction:** Retail `0x12344A7B` applies `1890514916` on the player only on tutorial maps (`231357.pcapng` `[96]` on `20202`; removed via `0x12344A7C` at `[3064]` right after tutorial quest completion `0x12341771` `[3061]`; re-added at `[3152]` on Whispering Island `20212`). It never appears in Solisium open-world captures (`kastleton`, `talandre`, `chat`, `chatnoticeboard.pcapng`). While it is active, the client never sends `[C2S] 0x12347178`, so the `F` key does nothing on NPCs, Waypoints and props. `EmitPostSpawnUnlockAsync` now applies it only when `ResolveWireMapId(...) != 20000`.
- **Four Gaps Keeping WASD Movement & Camera Rotation Locked Post-Spawn:**
  1. **Missing Walk/Run Speed Stat (`282 = 600`) & Secondary `#98` / `0x12346E77` Combat Stats:** `BuildPlayerStats` omitted stat `282` (`base=600, total=600`, matching `MoveSpeed=600.0f`), stat `288` (`21200`), `189` (`8000`), `5..7, 13, 15, 45..50, 95, 117..131, 253`, and `0x12346E77` secondary stats `51..55, 59..61, 181, 182`.
  2. **Incomplete Actor Controller States (`0x12346F78 #4` & `0x12344A7B/D/A`):** Live `0x12346F78` registers 4 `ZoneActorStateInline` entries (`1803970572`, `1883608798`, `1883534806`, `1881173758`), and post-spawn `S2C` emits `0x12344A7B` (`1883608798`), `0x12344A7D` (`ZoneActorAttrTimerNotify` `1890502648`, `4239782034`), and `0x12344A7A` (`ZoneActorStateLinkNotify` `1890989026`, `1890469704`, `1901294888`).
  3. **Unanswered Post-Spawn Readiness / Leaderboard Queries & Tick/HUD Markers:** `WorldPacketRouter` was ignoring or returning empty `0B` replies to `[C2S] 0x12344436` (expected `0x12344437` `ZoneReadyStatsReply`), `0x123474B3` (`0x123474B4` `ZoneScheduleTimersNotify`), `0x1234789C->789D`, `0x12344769->476A` (`+0x12344974`, `0x12346660`), and `0x12346578->6579`, `0x12346551->6552`, `0x1234657E->657F` (`ZoneLeaderboardReply`), and omitted `0x12346FB1` (`ZoneTickMarkerNotify`), `0x12346FCE` (`ZoneHudFlagsNotify`), and `0x12346F0E..0x12346F2B` readiness sub-acks.
  4. **Tutorial Combat Modal Gate (`0x12346478`):** Live Open-World spawn (`243.3s` in `231357.pcapng`, immediate `[C2S] 0x12347A62` 101ms later) omits `ZoneTutorialStepNotify ("1_Tutorial_FI_Combat_00")`; removed that modal step from `EmitPostSpawnUnlock`.

### 12:37–12:39 AM Post-Spawn Control Unlock, Starter Gear & Skill Bar Diff (`231357.pcapng` vs Local World Spawn)

- **Root Cause of Camera/Movement Lock & Empty Skill Bar:**
  - `tcp_10000_20261206_003735.log` confirmed clean Gate handoff (`127.0.0.1:11000`), and `"Vaelor"` spawned alive in the 3D world.
  - Comparing our local spawn sequence against `captures/tcp_10000-11000-11003_live_20261205_231357.pcapng` (`0ms` -> `16,575.6ms` first `[C2S] 0x12347A62` movement) revealed three missing pieces:
    1. **Control & Input Unlock + Readiness Handshake:** In `231357.pcapng`, `S2C[6]` emits `0x12346F9E` (`SNR_FI_CS_01_Nightmare`) locking input (`0x12346F66` empty) for `14.2s` until `[C2S] 0x12346F6A` triggers `[S2C] 0x12347A3B` (position unlock) + `0x12346F73` (`SNR_FI_CS_01_Nightmare` cutscene stop) + `0x12346F66 (#2=1)` (**input & camera unlock**) + `0x12346478 ("1_Tutorial_FI_Combat_00")`, plus `0x12346F76` (movement/camera physics `650.0f`), `0x12346F5E` (gameplay limits), `0x12344474` (actor combat/world registration), and 1-to-1 replies for `[C2S]` readiness queries (`0x1234441C->441D`, `0x12346FC6->6FC5`, `0x12341658->1659`, `0x1234686D->686E`, `0x12347433->7435`, `0x12340266->0267`, `0x12340232->0233`, `0x123478FE->78FF`, `0x12344436->4437`, `0x1234440F->4400`, `0x12344375->4376`, `0x12347829->782A`, `0x12346829->682A`, `0x12346F10->6F80`).
    2. **Starter Equipment & Inventory (`0x12347F79 #35/#37` + `0x1234683A` + `0x1234165C/B`):** Live `0x12347F79` carries 6 starter gear pieces (`20084002`, `20024002`, `21244002`, `21484002`, `21264002`, `21304002`) in `#35` and `30200004` x100 in `#37`, bound to slots `#7, #8, #11..#14` in `0x1234683A`.
    3. **Starter Skills & Quickslot Bar (`0x12347F79 #34/#43/#177` + `0x1234687A/79/7B/78` + `0x12341E6B/79`):** Live `S2C[1]` sends `61` starter skills (`#34` + `#43` packed varints + `#177` 12 variant tables + `0x1234687A` ranks + `0x12346879` IDs + `0x1234687B` group IDs + `0x12341E6B/79` quickslot presets), and `S2C[3]` sends `0x12346878` (`ZoneActiveSkillBarNotify`) equipping weapon variants onto active hotbar slots.
  - Seeded PostgreSQL (`character_equipment`, `character_inventory`, and new `character_skills` table via EF Core migration `20261206004500_AddCharacterSkillsAndStarterSeed`) + `StarterLoadoutSeed` for both new characters and existing characters (`"Vaelor"`), and wired the complete unlock + loadout sequence in `WorldPacketRouter`.

### 12:22 AM Alive-Spawn Vitals & Movement-Sync Fix (`tcp_10000_20261206_002217.log` vs `tcp_10000-11000-11003_live_20261205_231357.pcapng`)

- **Confirmed Exact Cause of `"Your character has died."` on Spawn:**
  - `TL.exe` reached the 3D world cleanly (`LibertyCore.Gateway` embedded World listener on `11100`/`11000`).
  - Live `S2C[1]` `0x12347F79` (`7,999B`) in `231357.pcapng` embeds `#47` (`ZonePlayerStats`: `#20 max_hp=5562`, `#22 life_state=2`, `#23 current_hp=5562`, `#24 current_mp=3000`, `#26 current_stamina=200`, plus `#96` level summary, `#97` base attribute caps, and `#98` stat rows `14` MaxHp, `16` HpRegen=`404900`, `28` MaxMp=`3000`, `29` MpRegen=`630000`, `168` MoveSpeed=`1200`, `200` MaxStamina=`200`, `201` StaminaRegen=`80000`) and `#48` (`ZoneActorStateInline`, `1803970572`, `life_mode=2`), paired with `0x12346870`, `0x12344A7B`, `0x12346F35`, `0x12347F7E`, and `S2C[3]` `0x12346E77` (`ZonePlayerStatsUpdate`).
  - Because `ZonePlayerLoadResponse` omitted `#47` (`Stats`) and `0x12346E77`, the client defaulted `CurrentHp`/`MaxHp` to `0` and entered the dead UI overlay.
- **Vitals, Respawn & Movement Fixes Implemented:**
  - **PostgreSQL & EF Core (`AddCharacterVitals` migration `20261206003000_AddCharacterVitals`):** Added `current_hp` (`5562`), `max_hp` (`5562`), `current_mp` (`3000`), and `max_mp` (`3000`) to `characters` and backfilled existing rows (`"Vaelor"`) automatically on `MigrateAsync()`.
  - **Spawn Batch & Safe-Place Respawn (`WorldPacketRouter`):** Emits full `#47` stats + `#48` actor state + `0x12346870` + `0x12344A7B` + `0x12346F35` + `0x12347F7E` + `0x12346E77` (`CurrentHp/MaxHp/CurrentMp/MaxMp/Stamina`) + `0x12346F70`, and provides `RespawnAtSafePlaceAsync` + `ReviveCharacterCommand` (`WorldCommandChannel`). *(// TODO: Unverified wire field — neither `231357.pcapng` nor local captures contain a `[C2S]` death/revive click opcode yet; unknown opcodes continue logging hex cleanly.)*
  - **No-Snap Movement Sync:** `HandleMoveSync` (`0x12347A62`), `HandleEntityStop` (`0x12347A7A`), `HandleSplineMove` (`0x12347A68`), and `HandleMapLoadedAck` no longer echo stale spawn coordinates when `[C2S]` payloads are stream-encrypted, preventing client rubber-banding.

### 12:13 AM Embedded World Fix (`captures/tcp_10000_20261206_001253.log` & `tcp_11000_20261206_001306.log`)

- **Confirmed Exact Root Cause:**
  - `captures/tcp_10000_20261206_001253.log` (`6,349` B) verified clean `"Vaelor"` Gate login, `0x1234F65B` (`418B`) character select (`character_id=45519275`, PostgreSQL persisted), and `0x1234F626` (`86B`: `world_host="127.0.0.1"`, `world_port_hint=22000`, `zone_id=20202`, transfer ticket `"2FE20333-663B-4316-9561-1606B9C4DE55"`).
  - `captures/tcp_11000_20261206_001306.log` (`703` B) recorded `[tcp_world_11000] Session ... (127.0.0.1:65458) failed to connect upstream 127.0.0.1:11100: No connection could be made because the target machine actively refused it` (`+2051ms`), confirming only `ControlApi`, `Gateway`, `PacketLogger`, and `Launcher` were running without standalone `LibertyCore.World`.
- **Modular-Monolith Fix:** Shared World TCP listeners (`11100`, `11103`, plus direct `11000`/`11003` when free) and 20Hz `WorldSimulationEngine` were moved into `LibertyCore.Shared/World/` and hosted directly inside `LibertyCore.Gateway` (`EmbeddedWorldHostedService`), while standalone `LibertyCore.World` continues to run the same engine and gracefully skips `SocketError.AddressAlreadyInUse` if ports are already bound.

### 12:04 AM `"Vaelor"` Character Select & World Upstream Check (`captures/tcp_10000_20261206_000428.log` & `tcp_11000_20261206_000444.log`)

- **Gate & DB Persistence Confirmed:** `0x1234F65B` (`442B` frame) rendered `"Vaelor"` / saved slot from PostgreSQL (`libertycore.characters`) on Character Selection with opening quest initialized, and `0x1234F626` (`86B`) directed `TL.exe` to `127.0.0.1:11000`.
- **`captures/tcp_11000_20261206_000444.log` (`703B`):** Confirmed `PacketLogger` accepted `TL.exe` (`127.0.0.1:55708`) on `0.0.0.0:11000`, and failed upstream `127.0.0.1:11100` (`ConnectionRefused`) solely because `LibertyCore.World` was not running. Start `dotnet run --project src/LibertyCore.World` alongside `ControlApi` and `Gateway`.
- **Verified String Wire Encoding (`proto3` UTF-8, No UTF-16LE / No `\0`):**
  - Inspected raw hex across `0x1234F65B` (`"DrakePwn"` = `4472616b6550776e`), `0x1234F612` (`"안녕하세요안녕하세요"` = `30` UTF-8 bytes), `0x12347F77` (`"Vaelor"` = `5661656c6f72`), `0x12347F69` (`"Vaelor888"` = `5661656c6f72383838`), and `0x12347F79` (`#2` UTF-8). All wire strings are standard Protobuf `proto3` UTF-8 without null terminators or UTF-16LE `FString` prefixes.
  - Note: `TL.exe` build `1.493.12.11086` hardcodes `"안녕하세요안녕하세요"` as its pre-tutorial placeholder in `[C2S] 0x1234F612 #3.#1`. `PacketRouter` maps that placeholder to the session's last `0x1234F650` checked name (or `"Vaelor"` fallback) while stripping any `\0` bytes in `HybridCharacterRepository`.

### 11:13–11:23 PM Complete Multi-Port Live Trace (`captures/tcp_10000-11000-11003_live_20261205_231357.pcapng` & `TL.log`)

- **Capture Scope (`LivePassive`, `pktmon --pkt-size 0`, `27,290` packets, `0` truncated):**
  1. **Port `10000` (Gate / Lobby Server, `193.203.4.8:10000`, `0.0ms`–`176.5s`):** `81` `[C2S]` (`1,643B`), `90` `[S2C]` (`4,806B`), `0` leftover bytes. Handles auth, world list, character list (`DrakePwn`), world select (`0x1234F653->54`), character create (`0x1234F612->13`), and enter-world handoff (`0x1234F622->23->25->26->2F`) redirecting to `world_host="193.203.4.13"` (`world_port_hint=22000` wire field; `TL.exe` opens TCP port **`11000`**).
  2. **Port `11003` (World RTT Probe, `193.203.4.13:11003`, `26.7s`–`31.5s`):** `0B` `[C2S]`, `0B` `[S2C]` — pure TCP latency/liveness check during Server Selection to the `GateLobbyEndpoint` ports (`11003`) from `0x1234F65E`.
  3. **Port `11000` (Unified World / Zone Server, `193.203.4.13:11000`, `174.8s`–`437.6s`):** `591` `[C2S]` (`27,236B`), `1,410` `[S2C]` (`150,156B`), **`0B` unframed remainder**. Serves **both** Tutorial Island (`zone_id=20202`, `Volume_Tutorial_TalkingIsland`, `(-856133.625, 630478.1875, -51117.01171875)`) **and** the Open-World transition (`zone_id=20212`, `WPRT_Elmoreden_P_MainGrid`, `(-881360.25, 617221.8125, -43119.6171875)`) over the same persistent TCP socket without opening a separate TCP port.
- **Port `11000` Framing, LZ4 Batching, and Asymmetric Cipher:**
  - **Framing:** Exact same 8-byte header as Gate (`[uint32 TotalLength ^ 0xB06C4A01][uint32 unmaskedOpcode]`).
  - **Bulk Compression (`S2C 0x12343987`):** `92` `[S2C]` packets carry raw **LZ4 block** payloads (no LZ4 frame header) containing concatenated `[TotalLength ^ 0xB06C4A01][Opcode][Payload]` subframes (`1,459` subframes total; e.g., initial world load `34,767B` -> `59,129B` unpacked).
  - **Cipher Boundary (`0x12347F78` -> `0x12347F6F`):**
    - `[C2S] 0x12347F78` (`ZoneEnterRequest`, `372B`) and `[S2C] 0x12347F6F` (`ZoneEnterKeyExchange`, `179B`) are plaintext `proto3` and exchange `176`-byte Base64 asymmetric key blobs (`0x80000000` + `128B`).
    - All subsequent `[S2C]` frames (including every unpacked `0x12343987` subframe) are **100% plaintext `proto3`**.
    - All subsequent non-empty `[C2S]` payloads preserve exact byte length (`len(ct) == len(pt)`) under a stateful RC4 stream cipher (`"Vaelor"` vs `"Vaelor888"` on `0x12347F76` XORs to distinct keystream bytes), while all opcode IDs and 0-byte readiness frames remain unmasked.
- **In-Tutorial Naming & Open-World Transition Observed on Port `11000`:**
  - `335.2s` `[C2S] 0x12347F76` (`8B`) → `[S2C] 0x12347F77` (`#1 error_code=7, #2="Vaelor"` — name unavailable); `339.0s` `[C2S] 0x12347F76` (`11B`) → `[S2C] 0x12347F77` (`#2="Vaelor888"`, available); `343.0s` `[C2S] 0x12347F68` (`11B`) → `[S2C] 0x12347F69` (`#2="Vaelor888", #4=1`). Post-`0x12347F6F` encrypted payloads are acknowledged in `WorldPacketRouter` with the session's character name so the in-tutorial naming prompt never hangs (`tests/LibertyCore.World.Tests` verifies `591/591` `[C2S]` frames, `56/56` unique opcodes, and `0` missing critical `[S2C]` milestones).
  - **Final Tutorial Boss HP-Threshold & Closing Cutscene (`20202`, `231357.pcapng` `[2276..2512]`):** Boss entity `19019416` (`NpcTemplateId=2020016`, `MaxHp=2600`) clamps at **`24 / 2600` HP (~1%)** (`[2276]` `dmg=126 -> rem_hp=24`, `[2291]` `dmg=0 -> rem_hp=24`; never emits `0x12346F6D` death or `0x12346F55` kill credit). Combat halts immediately and emits `[S2C] 0x12346F2E` (clear target) → `[S2C] 0x12346F66` (`0B`, lock input) → `[S2C] 0x12346F50` (`"Cam_Trigger_Codex0_008_A"`, `"Cam_Trigger_Codex0_008_B"`) → `[S2C] 0x12346F9E` (`"SNR_FI_CS_20_MeetYan"`, `pos=(-874814.56, 633016.0, -51079.0)`, `heading=65538`). Client syncs via `[C2S] 0x12346F91 -> [S2C] 0x12346F92` and completes/skips via `[C2S] 0x12346F6A`, upon which the server emits `[S2C] 0x12346F73` (`"SNR_FI_CS_20_MeetYan"`), `[S2C] 0x12346F66` (`#2=1`), `[S2C] 0x12341771` (`7015825462339568901`), `[S2C] 0x12346F7B` (boss despawn), persists `(20212, -881360.25, 617221.8125, -43119.6172)` to PostgreSQL, and triggers the open-world zone transfer.
  - `417.6s`–`418.2s` Tutorial → Open World transition (`20202` → `20212`): `[S2C] 0x12347A73` (`zone=20212`) → `[S2C] 0x12347A7D` (`zone=20212, pos=(-881360.25, 617221.8125, -43119.6172), heading=109590, prev=20202`) → `[C2S] 0x12347A7E` (`0B`) → `[C2S] 0x12347A7F` (`0B`) → `[S2C] 0x12346F78` + `0x12347A70` (`zone=20212`).

### 10:52 PM Live Character Creation & Tutorial World Handoff (`captures/tcp_10000_live_20261205_225257.pcapng` & `TL.log`)

- **Capture Scope (`LivePassive`, `pktmon --pkt-size 0`):** `1,688` packets (`218` KB, `all caplen == origlen`) capturing TCP port `10000` across `193.203.4.1:10000` (`EU`, `480B` C2S / `4,948B` S2C) and `193.203.4.8:10000` (`AS`, `1,898B` C2S / `12,484B` S2C).
- **Encryption Check Result:** **No post-handshake encryption.** Every Lobby, Character Creation, and Enter World frame uses the exact same `[uint32 TotalLength ^ 0xB06C4A01][uint32 unmaskedOpcode]` header and **unencrypted `proto3`** payloads.
- **Character Creation Sequence (`193.203.4.8:10000`):**
  1. `[C2S] 0x1234F612` (`244B`, `GateCreateCharacterRequest`, `schemas/lobby.proto`): `#2 world_code=84`, `#3 GateCreateCharacterData { #1 character_name, #2 body_type=2, #10 appearance_blob (200B) }`, `#5 unknown_field_5=40`.
  2. `[S2C] 0x1234F613` (`319B`, `GateCreateCharacterResponse`) + `[S2C] 0x1234F65E` (`GateWorldListResponse`): Returns `#1 GateCharacterSummary` with `world_id=10858`, `world_code=84`, `character_id=31805046`, `character_guid=674757165567686427`, `200B` echoed `appearance_blob`, and `#23 GateZonePosition { zone_id=20202, x=-856133.625, y=630478.1875, z=-51117.01171875 }`.
- **Enter World & Zone Transfer Sequence (`193.203.4.8:10000`):**
  1. `[C2S] 0x1234F622` (`5B`, `GateEnterWorldRequest`, `schemas/world.proto`): `#1 uint64 character_id=31805046`.
  2. `[S2C] 0x1234F623` (`4B`, `GateEnterWorldResponse`): `#2=1`, `#4=b""`.
  3. `[S2C] 0x1234F625` (`2B`, `GateTransitionStateNotify`): `#2=1` (vs empty `0B` on lobby entry).
  4. `[S2C] 0x1234F626` (`75B`, `GateWorldTransferInfo`): `#1 world_host="193.203.4.10"`, `#2 world_port_hint=22000`, `#4 zone_id=20202`, `#5 GateTimestamp`, `#6=1`, `#8 GateWorldTransferTicket { transfer_ticket="02712FBF-84B0-01DD-7019-040000005D15", unknown_field_2=10938 }`.
  5. `[S2C] 0x1234F62F` (`0B`): Empty post-transfer acknowledgment.
- **Secondary Ports Observed in `TL.log` (`22:56–23:02`, Uncaptured):**
  - Because `LiveCapturePorts` was `[10000]`, Lobby port **`11003`** (`193.203.4.5:11003`, `193.203.4.13:11003`) and Tutorial Zone port **`11000`** (`193.203.4.10:11000`, logged as `RemoteEndpoint(193.203.4.10:11000) Disconnected` at `23:02:18`) were not captured. `LiveCapturePorts` has been expanded to `[10000, 11000, 11003]` so dedicated Zone packets can be decoded from the next capture without guessing opcodes.

### 7:35–7:38 PM Local Pre-Create & Name-Check Trace (`captures/tcp_10000_20261205_193535.log` & `http_control_20261205.log`)

- **Pre-Create `[C2S]` Gate Packets (`schemas/lobby.proto`):**
  - `0x1234F601` (`GateLobbyStateNotify`): `08 01` (`state=1`) on opening Create Character, `0B` (`state=0`) on exit.
  - `0x1234F604` (`GateLobbySettingNotify`): `08 09 10 04` (`unknown_field_1=9`, `unknown_field_2=4`).
  - `0x1234F650` (`GateCharacterNameCheckRequest`): `12 06 56 61 65 6C 6F 72` (`#2 character_name="Vaelor"`). *(Note: `[S2C] 0x1234F651` reply remains uncaptured — `// TODO: Unverified wire field`.)*
- **New HTTPS Endpoint (`http_control_20261205.log` ~19:38):**
  - `POST https://api.g.nc.com/mobile_warehouse/v1.0/my/items` (`{"page_index":1,"page_size":1,"include_empty":1}`), plus user-level storage bucket `TL.USER.{guid}.6B13CCD7`. Implemented in `LibertyCore.ControlApi` returning `200 OK` `{}` (`// TODO: Unverified wire field`).

### 6:19 PM First Gate TCP Capture (`captures/tcp_10000_20261205_181948.log`)

- **Capture Rule & Session:** `tcp_gate_10000 (tcp)` (`0.0.0.0:10000` → `127.0.0.1:7000`), started `2026-12-05T18:19:48.9640884+11:00`, `PacketLogger` closed at `18:19:57.8212608+11:00` (`+8857ms`).
- **Exact Wire Bytes (`[C2S]` `+1ms`, 8 bytes; `[S2C]`: 0 bytes):**
  ```text
  0000  09 4A 6C B0 5D F6 34 12                           |.Jl.].4.|
  ```
- **Observed Interpretations (`// TODO: Unverified wire field`):**
  - Little-endian `uint64`: `0x1234F65DB06C4A09`
  - Little-endian `uint32[0]`: `0xB06C4A09` (`2,959,886,857`), `uint32[1]`: `0x1234F65D` (trailing `uint16` `34 12` = `0x1234` LE)
  - Not a Protobuf message (`schemas/lobby.proto` / `schemas/gateway.proto` remain uncreated until verified Protobuf wire payloads are captured).
- **Cross-Referenced Timing & Root Cause of Premature Disconnect (`http_control_20261205.log` + `TL.log`):**
  1. `18:19:48.900`: `POST /MobileAppConfigSdk/app/policy/maintenance` → `HTTP 200` (`0ms`).
  2. `18:19:48.964` (`+0ms`): `TL.exe` connected to `193.203.4.8:10000` → `PacketLogger` → `Gateway`.
  3. `18:19:48.965` (`+1ms`): `TL.exe` sent the 8-byte `[C2S]` preamble `09 4A 6C B0 5D F6 34 12`.
  4. **`18:19:48.988` (`+24ms`):** `TL.log` logged `FTcpConnection::ReceiveMessages(): Disconnected by remote or failed to receive data.` (`LogGameFSM: Warning: GF::HGSDU IsTimeOut[0] CurState[4]`). Cause: `LibertyCore.Gateway`'s placeholder `PacketFramer.TryReadFrame` interpreted bytes `0..3` (`0xB06C4A09`) as a `uint32` payload length exceeding `MaxPacketPayloadBytes` (`65536`) and immediately called `clientCts.Cancel()`, closing the TCP socket.
  5. **`18:19:49.000` (`+36ms`, `12ms` after socket close):** `POST https://api.g.nc.com/sessions/v1.0/authn_token` (`{"app_id":"9D3DBCE0-DFD0-4249-B786-E273AD7BF98C"}`) reached `ControlApi` and returned `HTTP 200` (`2ms`).
- **Gateway Fix & Open Question:** `LibertyCore.Gateway` previously switched to `Gateway:RawCaptureMode = true` so `TcpGatewayService` logged every `[C2S]` chunk verbatim and held the socket open instead of terminating on unverified framing. The `18:27:21` capture answered this open question cleanly (see below).

### 6:25–6:27 PM Gate TCP Framing & Protobuf Auth Decode (`captures/tcp_10000_20261205_182721.log`)

- **Capture Rule & Session:** `tcp_gate_10000 (tcp)` (`0.0.0.0:10000` → `127.0.0.1:7000`, `Gateway:RawCaptureMode = true`), started `2026-12-05T18:27:21.3950707+11:00` (`4` `[C2S]` frames, `0` `[S2C]` bytes).
- **Captured Wire Frames (`[C2S]`):**
  1. `+0ms` (`8` bytes): `09 4A 6C B0 5D F6 34 12` (`LE`: len `0xB06C4A09`, op `0x1234F65D` — `GateHeartbeat`, 0-byte payload)
  2. `+44ms` (`99` bytes — sent `34ms` after `POST /sessions/v1.0/authn_token` returned at `18:27:21.405`):
     ```text
     0000  62 4A 6C B0 61 F6 34 12  1A 2B 75 71 49 43 43 58  |bJl.a.4..+uqICCX|
     0010  51 63 79 48 34 2D 79 6B  36 61 4B 51 64 37 67 4E  |QcyH4-yk6aKQd7gN|
     0020  4A 30 61 4C 5A 57 57 4B  79 30 69 64 56 31 31 78  |J0aLZWWKy0idV11x|
     0030  43 39 4E 45 49 22 02 65  6E 32 24 39 35 32 30 43  |C9NEI".en2$9520C|
     0040  42 31 38 2D 34 45 33 37  2D 46 38 37 44 2D 41 32  |B18-4E37-F87D-A2|
     0050  41 30 2D 44 35 42 39 31  46 44 36 43 30 30 46 38  |A0-D5B91FD6C00F8|
     0060  01 58 02                                          |.X.|
     ```
  3. `+25731ms` (`8` bytes): `09 4A 6C B0 5D F6 34 12` (`GateHeartbeat`)
  4. `+85736ms` (`8` bytes): `09 4A 6C B0 5D F6 34 12` (`GateHeartbeat`, ~60s interval)
- **Verified Frame Header Proof (`uint32[0]` Length XOR Mask):**
  - **Build `1.494.12.11121` (`0xB06C4DC2`, verified in `captures/tcp_10000_20261212_234404.log` & `tcp_10000_20261212_234836.log`):**
    - Frame #1 (`WorldListRequest 0x1234F65D`): `0xB06C4DCA ^ 0xB06C4DC2 = 0x00000008` (`8` bytes total = `8B` header + `0B` payload).
    - Frame #2 (`GateAuthRequest 0x1234F661`): `0xB06C4DA1 ^ 0xB06C4DC2 = 0x00000063` (`99` bytes total = `8B` header + `91B` payload).
  - **Build `1.493.12.11086` (`0xB06C4A01`, legacy capture `captures/tcp_10000.pcapng`, auto-detected by `GateFrameCodec`):**
    - Frame #1/#3/#4: `0xB06C4A09 ^ 0xB06C4A01 = 0x00000008` (`8` bytes total = `8B` header + `0B` payload).
    - Frame #2: `0xB06C4A62 ^ 0xB06C4A01 = 0x00000063` (`99` bytes total = `8B` header + `91B` payload).
- **Verified `proto3` Decode of Frame #2 (`0x1234F661` `GateAuthRequest`, `schemas/gateway.proto`, 91/91 payload bytes consumed, unencrypted):**

| Field # | Wire Type | Proto Type & Field Name | Observed Value (`18:27:21`) | Verification Status |
| :--- | :--- | :--- | :--- | :--- |
| `3` | `2` (len `43`) | `string authn_token` | `"uqICCXQcyH4-yk6aKQd7gNJ0aLZWWKy0idV11xC9NEI"` | Verified (`ControlApi` `/sessions/v1.0/authn_token` output) |
| `4` | `2` (len `2`) | `string language_code` | `"en"` | Verified |
| `6` | `2` (len `36`) | `string client_guid` | `"9520CB18-4E37-F87D-A2A0-D5B91FD6C00F"` | `// TODO: Unverified wire field` (role unverified) |
| `7` | `0` (varint) | `int32 unknown_field_7` | `1` | `// TODO: Unverified wire field` |
| `11` | `0` (varint) | `int32 unknown_field_11` | `2` | `// TODO: Unverified wire field` |

- **Next Missing Piece (`[S2C]` Gate Response):** Resolved by `captures/tcp_10000.pcapng` below.

### 7:20–7:22 PM Untruncated Multi-Region Gate Capture (`captures/tcp_10000_full.pcapng`)

- **Capture Scope:** Full-payload `--pkt-size 0` capture (`1,714` packets, `all caplen == origlen`), recording two complete live Gate TCP sessions:
  1. **`AS` Gate (`193.203.4.8:10000`):** `4` worlds (`10858`, `10862`, `10866`, `10870`), `4` Lobby endpoints (`193.203.4.13`, `.12`, `.10`, `.11` on port `11003`), and character `DrakePwn` (`918B` `0x1234F65B`).
  2. **`EU` Gate (`193.203.4.1:10000`):** `5` worlds (`10874..10890`), `5` Lobby endpoints (`193.203.4.5`, `.7`, `.6`, `.4`, `.3` on port `11003`), `0`-character `0x1234F65B` (`393B`), plus World Select (`0x1234F653` -> `0x1234F654` -> client TCP connect to `193.203.4.5:11003`).
- **Two Exact Root Fixes Uncovered for `ServerData RealmGroup Count [0]` (`19:07:00`):**
  1. **`GateWorldListBody` (`0x1234F65E` `#2` & `0x1234F65B` `#5`) includes `#3 repeated GateLobbyEndpoint`:** `{ #1 string region_code, #2 string host, #3 int32 port }` (live: `11003`; local emulator defaults to `127.0.0.1:10000` via `Gateway:LobbyEndpointHost` / `LobbyEndpointPort`).
  2. **`GateCharacterListResponse` (`0x1234F65B`) is NEVER 0 bytes even with 0 characters:** Live `EU` (`0` characters, `393B`) sends `#3 = 12`, `#4 = GateTimestamp`, **`#5 = GateWorldListBody`** (byte-for-byte identical to `0x1234F65E.body`), `#6 = {1: 60, 2: 10}`, `#7 = [{2: 2}, {1: 1}]`, **followed immediately by `[S2C] 0x1234F65E`** in the same response burst.
- **New Server-Selection Opcodes (`193.203.4.1:10000` at `+6264.8ms`–`+8084.7ms`):**
  - `[C2S] 0x1234F653` (`3B`: `08 D4 01`): **`GateSelectWorldRequest`** (`world_code = 212`, matching `world_id = 10878`).
  - `[S2C] 0x1234F654` (`5B`: `08 9C 9B 95 0F`): **`GateSelectWorldResponse`** (`enter_token = 31804828`), after which `TL.exe` opens a TCP socket to **`GateLobbyEndpoint` (`193.203.4.5:11003` in live; `127.0.0.1:10000` locally)**.
  - `[S2C] 0x1234F625` (`0B`): Empty notification (`+8084.7ms`, `// TODO: Unverified wire field`).

### 7:06–7:08 PM Local Server-Selection Test & Root Cause (`captures/tcp_10000_20261205_190700.log` + `TL.log`)

- **Confirmed Progression:** With all 14 opcodes enabled, `TL.exe` cleared login cleanly and opened the in-game **Server Selection** screen (`19:07:00`).
- **Root Cause of Empty Region Dropdown & Server List (`TL.log`):**
  - `19:07:00.500`: `LogGameLobby: Error: ServerData RealmGroup Count [0] != AppConfig RealmGroup Count [3]`
  - `19:07:07.980`: `LogServerSelectWidget: Warning: [UTLUserWidgetServerSelectFrame::UpdateRealmList] Not Found RealmGroup, RealmGroupID : -1`
  - Why: `captures/tcp_10000.pcapng` was captured at `pktmon`'s default `128`-byte Ethernet truncation (`74` TCP payload bytes per frame), slicing off bytes `74..301` (`228` bytes) of live `[S2C] 0x1234F65E` (`GateWorldListResponse`, `302` bytes) and the trailing `302`-byte frame bundled in segment #10 (`0x1234F65B`). Those truncated bytes hold the 3 `RealmGroup` entries expected by `TL.exe` (`// TODO: Unverified wire field` until an untruncated `--pkt-size 0` capture is recorded).
- **New Post-Auth HTTP Routes (`http_control_20261205.log` lines `38591` & `38611`):**
  - `GET /mpay/v1.0/payments/rebilling/count` → `200 OK` `{}` (`// TODO: Unverified wire field`)
  - `GET /conti-view/v1.0/contents/tlglobal/tl-ignore-steam-dlc?lang=ko-KR` → `200 OK` `{}` (`// TODO: Unverified wire field`)
- **New `[C2S]` Disconnect Opcode (`tcp_10000_20261205_190700.log` at `+60188ms`):**
  - Wire bytes (`10` bytes): `0B 4A 6C B0 7F F6 34 12 08 01` → opcode **`0x1234F67F`** (`GateDisconnectNotify`, `reason = 1`, `// TODO: Unverified wire field`).

### 6:54–6:56 PM Full Bidirectional Gate TCP Trace (`captures/tcp_10000.pcapng`)

- **Capture Scope:** Passive Windows trace (`captures/tcp_10000.pcapng`, `2,564,216` bytes, `18,722` Ethernet frames). Note: the trace captured `192.168.1.137:54874 <-> 193.203.4.8:10000` (no `206.127.147.8` flow present) with an effective Ethernet `caplen = 128` bytes (`74` TCP payload bytes per segment), so frames `<= 74B` (`0x1234F65D`, `0x1234F658`, `0x1234F635/36`, `0x1234F628/29`, `0x1234F65A`, `0x1234F679/7A`, `0x1234F615/16`) are 100% complete, while `0x1234F65E` (`302B`) and `0x1234F65B` (`931B`) contain their complete leading structures and are truncated past byte `74`.
- **Unmasked Opcode Proof:** Six request/response pairs satisfy exact integer increment **`responseOpcode = requestOpcode + 1`** across both odd and even wire values (`0x5D->0x5E`, `0x35->0x36`, `0x28->0x29`, `0x5A->0x5B`, `0x79->0x7A`, `0x15->0x16`), proving bytes `4..7` are **plain unmasked `uint32` little-endian opcodes**.
- **Ordered Bidirectional Exchange (`192.168.1.137:54874 <-> 193.203.4.8:10000`):**
  1. `+22.7ms` `[C2S] 0x1234F65D` (`8B`, `0B` payload): **WorldListRequest** (`09 4A 6C B0 5D F6 34 12`). *(Earlier unresponded captures saw `0x1234F65D` retried every `60.0s`.)*
  2. `+317.0ms` `[S2C] 0x1234F65E` (`302B` total, `74B` captured): **WorldListResponse** (`GateWorldListResponse` `proto3`):
     - `body` (field `#2`) → 3 complete `GateWorldConfigEntry` items (`{key=8, value=120}`, `{key=10, value=1080}`, `{key=14, value=599}`) + complete 41-byte first `GateWorldServerInfo` (`world_id=10858`, `world_code=84`, `fields 4,5,6=1`, `12=2`, `13=20`, `15=2`, `region_code="AS"`, `19=1`, `21=1600`, `22=118`, `25,26,28=1`); remaining `worlds` entries truncated past `74B`.
  3. `+400.0ms` `[C2S] 0x1234F661` (`156B` total, `74B` captured): **GateAuthRequest** (`authn_token` = live 100-char GUID Base64 token issued by `api.g.nc.com`).
  4. `+660.8ms` `[S2C] 0x1234F658` (`32B` total, **24/24B full payload**): **GateAuthResponse** (`GateAuthResponse` `proto3`):
     - `#1 uint64 account_uid` = `174322001`
     - `#2 GateTimestamp server_time` = `{ seconds = 1796457268, nanos = 344823300 }`
     - `#3 int32 unknown_field_3` = `1`
     - `#4 int32 unknown_field_4` = `1080`
  5. `+668.5ms` `[C2S] 0x1234F635` (`8B`) → `+863.9ms` `[S2C] 0x1234F636` (`8B`): Post-auth empty query #1 (`// TODO: Unverified wire field`).
  6. `+868.9ms` `[C2S] 0x1234F628` (`8B`) → `+1066.9ms` `[S2C] 0x1234F629` (`8B`): Post-auth empty query #2 (`// TODO: Unverified wire field`).
  7. `+1068.5ms` `[C2S] 0x1234F65A` (`8B`, `0B` payload): **CharacterListRequest**. *(Also note `+43872.3ms`: client re-sent `0x1234F65D` → server replied `0x1234F65E` `302B` when refreshing Server Select.)*
  8. `+1504.9ms` `[S2C] 0x1234F65B` (`931B` total, `74B` captured): **CharacterListResponse** (`GateCharacterListResponse` `proto3`): `repeated GateCharacterSummary characters = 2` (`world_id=10870`, `unknown_field_2=1984`, `character_id=7977130`, `character_name="DrakePwn"`, `unknown_field_5=1`, `unknown_field_7=110`, repeated `unknown_attributes_9`; `0` characters encodes cleanly as `0` payload bytes = `8B` frame).
  9. Keep-alive loop #1 (`+10.3s`, then every **`10.0s`**): `[S2C] 0x1234F679` (`18B`, `10B` `GateServerPing` `int64 filetime_utc = 1`, matching Windows `DateTime.UtcNow.ToFileTimeUtc()`) → `[C2S] 0x1234F67A` (`18B`, client echoes identical `filetime_utc`).
  10. Keep-alive loop #2 (`+11.7s`, then every **`3.0s`**): `[C2S] 0x1234F615` (`16B`, `8B` `GateClientPing` `GateTimestamp client_time = 1`) → `[S2C] 0x1234F616` (`16B`, server echoes identical `client_time`).

### Initial `[C2S]` Handshake Bytes (`captures/loopback.pcapng`)

- **Observed NCSoft Flow:** `192.168.1.137:53673 -> 216.107.244.204:443` (`tlcrash.gg.nc.com`)
- **Initial `[C2S]` Frame (449 bytes, TLS 1.2/1.3 Record `0x16 0x03 0x01`, Handshake Type `0x01` ClientHello, SNI `tlcrash.gg.nc.com`):**
  ```text
  16 03 01 01 bc 01 00 01 b8 03 03 11 cc 1d 9a 61
  ee 33 ad 94 66 6e 32 43 be f5 43 3c 7b 10 a8 59
  22 b5 7c c3 5e 74 61 c9 7b f0 b8 20 87 99 c4 c0
  97 bf 2e 57 19 62 d4 4d aa 79 a0 5f 38 33 56 92
  ```
- **Subsequent `[C2S]` Handshake & Data Frames on Same Flow:**
  - `342` bytes: TLS `ClientKeyExchange` (`16 03 03 01 06 10 00 01 02 ...`)
  - `373` bytes / `405` bytes: TLS `Application Data` (`17 03 03 01 70 ...` / `17 03 03 01 90 ...`)
- **Server Certificate Observed (`[S2C]`):** Sectigo (`*.gg.nc.com`, `gg.nc.com`).

> [!IMPORTANT]
> No `*.amazongames.com` or unencrypted raw TCP gateway/world ports appeared in `captures/dns_lookup.pcapng` or `captures/loopback.pcapng`. Downstream lobby/gateway/world endpoints are likely returned dynamically inside HTTPS bootstrap/API responses from `mobileappconfig.g.nc.com` / `api.g.nc.com` (or require a loopback/TLS-hook capture).

---

## Packet Header Framing

> [!NOTE]
> Verified bidirectionally across all 62 unique `[C2S]` and `[S2C]` frames (14 opcodes) in `captures/tcp_10000.pcapng`. `LibertyCore.Gateway` uses `PacketFramer` (`TryReadFrame` / `WriteFrame`) and `PacketRouter` with `Gateway:RawCaptureMode = false`.
> `[S2C]` and `[C2S]` use the **exact same 8-byte header**, with plain unmasked `uint32` opcodes and unencrypted `proto3` payloads.

| Offset | Size (Bytes) | Field | Endianness | Description | Status |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `0x00` | `4` | `Masked Total Length` | `LE` (`uint32`) | `TotalFrameLength ^ 0xB06C4A01` (verified on `8B`, `16B`, `18B`, `32B`, `156B`, `302B`, and `931B` frames) | Verified (`tcp_10000.pcapng`) |
| `0x04` | `4` | `Opcode` | `LE` (`uint32`) | Unmasked `uint32` opcode (`0x1234F615`–`0x1234F67A`; `res = req + 1` verified across 6 pairs) | Verified (`tcp_10000.pcapng`) |
| `0x08` | `TotalFrameLength - 8` | `Payload` | N/A | Unencrypted Protobuf-encoded (`proto3`) message bytes (`0B` for empty queries/acks) | Verified (`tcp_10000.pcapng`) |

---

## Encryption & Compression Notes

- **Transport Security (ControlApi):** Verified TLS 1.3 + HTTP/1.1 completion across all 5 hosts (`lagavulin.ncsoft.com`, `tlcrash.gg.nc.com`, `mobileappconfig.g.nc.com`, `api.g.nc.com`, and `kilchoman.ncsoft.com`) using `LibertyCore.ControlApi`'s 2-tier CA-signed chain (`libertycore-root-ca.cer` → `libertycore-server.pfx`). Client now proceeds past login to the Title Screen and attempts TCP `FTcpConnection` to the Gate Server.
- **Gateway & World Transport / Cipher:** Both port `10000` (Gate/Lobby) and port `11000` (Unified World/Zone) use the static `uint32` length XOR mask (`0xB06C4A01`) and **unmasked** `uint32` opcodes (`tcp_10000.pcapng`, `tcp_10000-11000-11003_live_20261205_231357.pcapng`). Port `10000` is unencrypted `proto3` in both directions. On port `11000`, after plaintext `0x12347F78` / `0x12347F6F` (`176B` Base64 `0x80000000` + `128B` asymmetric key exchange), `[S2C]` remains 100% plaintext `proto3`, whereas non-empty `[C2S]` payloads use a length-preserving RC4 stream cipher. **Verified 2026-12-16:** `ClientTransportCrypto.ServerHandshake` completes SRP-6a from the ticket secret and `A` blob, and `DeriveKey` produces the 64-byte RC4 key for continuous C2S decryption. Port `11003` carries 0 application bytes (TCP RTT probe only).
- **Bulk Compression:** Port `11000` `[S2C] 0x12343987` wraps concatenated `[TotalLength ^ 0xB06C4A01][Opcode][Payload]` frames inside a single **raw LZ4 block** (`K4os.Compression.LZ4` / managed LZ4 block codec; 92 batches -> 1,459 subframes observed).

---

## Opcode Registry

> [!NOTE]
> `schemas/common.proto` defines `EmptyPayload` strictly as a Phase 1 scaffolding message to verify `Grpc.Tools` compilation; it is not bound to any wire opcode.

| Opcode (Hex) | Opcode (Dec) | Direction | Proto Message | Milestone Phase | Status / Notes |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `0x1234F65D` | `305460829` | `C -> S` | *(empty, 0 bytes)* | Phase 3 | Verified `WorldListRequest` (`tcp_10000.pcapng` at `+22.7ms` and `+43.8s`; retried every `60.0s` if unanswered) — handled in `PacketRouter` |
| `0x1234F65E` | `305460830` | `S -> C` | `GateWorldListResponse` (`schemas/gateway.proto`) | Phase 3 | Verified `WorldListResponse` (`294B` AS / `363B` EU in `tcp_10000_full.pcapng`; configs + worlds + `#3 GateLobbyEndpoint`) — sent by `PacketRouter` |
| `0x1234F661` | `305460833` | `C -> S` | `GateAuthRequest` (`schemas/gateway.proto`) | Phase 3 | Verified `GateAuthRequest` (`182721.log` `99B`, `tcp_10000.pcapng` `156B`) — decoded & validated in `PacketRouter` |
| `0x1234F658` | `305460824` | `S -> C` | `GateAuthResponse` (`schemas/gateway.proto`) | Phase 3 | Verified `GateAuthResponse` (`32B`, full `24/24B` `proto3` decoded in `tcp_10000.pcapng`) — sent by `PacketRouter` |
| `0x1234F635` | `305460789` | `C -> S` | *(empty, 0 bytes)* | Phase 3 | Verified post-auth query #1 (`tcp_10000.pcapng` `+668.5ms`; `// TODO: Unverified wire field` for semantic name) — handled in `PacketRouter` |
| `0x1234F636` | `305460790` | `S -> C` | *(empty, 0 bytes)* | Phase 3 | Verified post-auth ack #1 (`tcp_10000.pcapng` `+863.9ms`) — sent by `PacketRouter` |
| `0x1234F628` | `305460776` | `C -> S` | *(empty, 0 bytes)* | Phase 3 | Verified post-auth query #2 (`tcp_10000.pcapng` `+868.9ms`; `// TODO: Unverified wire field` for semantic name) — handled in `PacketRouter` |
| `0x1234F629` | `305460777` | `S -> C` | *(empty, 0 bytes)* | Phase 3 | Verified post-auth ack #2 (`tcp_10000.pcapng` `+1066.9ms`) — sent by `PacketRouter` |
| `0x1234F65A` | `305460826` | `C -> S` | *(empty, 0 bytes)* | Phase 4 | Verified `CharacterListRequest` (`tcp_10000.pcapng` `+1068.5ms`) — handled in `PacketRouter` |
| `0x1234F65B` | `305460827` | `S -> C` | `GateCharacterListResponse` (`schemas/gateway.proto`) | Phase 4 | Verified `CharacterListResponse` (`918B` AS / `393B` EU with 0 chars in `tcp_10000_full.pcapng`; includes `#5 GateWorldListBody`, `#6`, `#7`, paired with `0x1234F65E`) — sent by `PacketRouter` |
| `0x1234F679` | `305460857` | `S -> C` | `GateServerPing` (`schemas/gateway.proto`) | Phase 3 | Verified `10.0s` FILETIME UTC keep-alive ping (`18B` in `tcp_10000.pcapng`) — sent by `TcpGatewayService.ServerPingLoopAsync` |
| `0x1234F67A` | `305460858` | `C -> S` | `GateServerPing` (`schemas/gateway.proto`) | Phase 3 | Verified `10.0s` client echo pong (`18B` in `tcp_10000.pcapng`) — handled in `PacketRouter` |
| `0x1234F615` | `305460757` | `C -> S` | `GateClientPing` (`schemas/gateway.proto`) | Phase 3 | Verified `3.0s` client Unix-timestamp ping (`16B` in `tcp_10000.pcapng`) — handled in `PacketRouter` |
| `0x1234F616` | `305460758` | `S -> C` | `GateClientPing` (`schemas/gateway.proto`) | Phase 3 | Verified `3.0s` server echo pong (`16B` in `tcp_10000.pcapng`) — echoed by `PacketRouter` |
| `0x1234F67F` | `305460863` | `C -> S` | `GateDisconnectNotify` (`schemas/gateway.proto`) | Phase 3 | Verified clean client exit notice (`10B`, `08 01` at `+60188ms` in `tcp_10000_20261205_190700.log`) — closes session cleanly in `PacketRouter` |
| `0x1234F653` | `305460819` | `C -> S` | `GateSelectWorldRequest` (`schemas/gateway.proto`) | Phase 4 | Verified world selection request (`3B`: `world_code = 212` in `tcp_10000_full.pcapng`) — handled in `PacketRouter` |
| `0x1234F654` | `305460820` | `S -> C` | `GateSelectWorldResponse` (`schemas/gateway.proto`) | Phase 4 | Verified world entry ticket (`5B`: `enter_token = 31804828` in `tcp_10000_full.pcapng`) before connecting to `GateLobbyEndpoint` — sent by `PacketRouter` |
| `0x1234F601` | `305460737` | `C -> S` | `GateLobbyStateNotify` (`schemas/lobby.proto`) | Phase 4 | Verified (`tcp_10000_20261205_193535.log`: `08 01` open / `0B` exit) — decoded & logged in `PacketRouter` |
| `0x1234F604` | `305460740` | `C -> S` | `GateLobbySettingNotify` (`schemas/lobby.proto`) | Phase 4 | Verified (`tcp_10000_20261205_193535.log`: `08 09 10 04`) — decoded & logged in `PacketRouter` |
| `0x1234F650` | `305460816` | `C -> S` | `GateCharacterNameCheckRequest` (`schemas/lobby.proto`) | Phase 4 | Verified (`tcp_10000_20261205_193535.log`: `#2="Vaelor"`) — decoded & checked against `ICharacterRepository` (`0x1234F651` S2C reply awaiting live capture) |
| `0x1234F612` | `305460754` | `C -> S` | `GateCreateCharacterRequest` (`schemas/lobby.proto`) | Phase 4 | Verified (`tcp_10000_live_20261205_225257.pcapng`: `244B`, `200B` appearance blob) — persisted via `ICharacterRepository` |
| `0x1234F613` | `305460755` | `S -> C` | `GateCreateCharacterResponse` (`schemas/lobby.proto`) | Phase 4 | Verified (`tcp_10000_live_20261205_225257.pcapng`: `319B`, includes tutorial `zone_position=20202`, paired with `0x1234F65E`) — sent by `PacketRouter` |
| `0x1234F622` | `305460770` | `C -> S` | `GateEnterWorldRequest` (`schemas/world.proto`) | Phase 5 | Verified (`tcp_10000_live_20261205_225257.pcapng`: `5B`, `#1 character_id`) — handled in `PacketRouter` |
| `0x1234F623` | `305460771` | `S -> C` | `GateEnterWorldResponse` (`schemas/world.proto`) | Phase 5 | Verified (`tcp_10000_live_20261205_225257.pcapng`: `4B`, `#2=1, #4=""`) — sent by `PacketRouter` |
| `0x1234F625` | `305460773` | `S -> C` | `GateTransitionStateNotify` (`schemas/world.proto`) | Phase 4 / 5 | Verified (`0B` on lobby entry in `tcp_10000_full.pcapng`; `2B` `#2=1` before `0x1234F626` in `225257.pcapng`) — sent by `PacketRouter` |
| `0x1234F626` | `305460774` | `S -> C` | `GateWorldTransferInfo` (`schemas/world.proto`) | Phase 5 | Verified (`225257` & `231357`: `75B`, host `193.203.4.13`, hint `22000` -> connects `:11000`, `zone_id=20202`, ticket UUID) — sent by `PacketRouter` (`WorldEndpointHost` default `127.0.0.1`) |
| `0x1234F62F` | `305460783` | `S -> C` | *(empty, 0 bytes)* | Phase 5 | Verified post-transfer release (`225257` & `231357`, `0B` immediately after `0x1234F626`) — sent by `PacketRouter` |
| `0x12347F78` | `305430392` | `C -> S` | `ZoneEnterRequest` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `231357.pcapng`: `372B` plaintext `proto3`, `#3` 176B B64 key, `#9` ticket) — handled in `WorldServer` |
| `0x12347F6F` | `305430383` | `S -> C` | `ZoneEnterKeyExchange` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `231357.pcapng`: `179B` plaintext `proto3`, `#1` 176B B64 server key) — sent by `WorldServer` |
| `0x12343987` | `305412487` | `S -> C` | *(raw LZ4 block of Gate frames)* | Phase 5 | Verified (`11000`, `231357.pcapng`: 92 batches decompressing to 1,459 subframes) — decoded/documented |
| `0x12341E6B` | `305405547` | `S -> C` | `ZoneQuickslotBarPresetsNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `216B`: quickslot presets `1..3`, slots `1..10`) — sent by `WorldPacketRouter` |
| `0x12341E79` | `305405561` | `S -> C` | `ZoneActiveQuickslotPresetNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `2B`: active preset `#2=1`) — sent by `WorldPacketRouter` |
| `0x12346870` | `305424496` | `S -> C` | `ZoneEntityIndexNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `8B`: `#1 entity_id`, `#2 entity_index=182`) — sent by `WorldPacketRouter` |
| `0x12344A7B` | `305416827` | `S -> C` | `ZoneActorStateNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `51B` on spawn: `state_hash=1803970572`, `life_mode=2`, `transform`) — sent by `WorldPacketRouter` |
| `0x12346F66` | `305426278` | `S -> C` | `ZoneInputControlNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `0B` = locked / `2B` `#2=1` = camera & movement unlocked) — sent by `WorldPacketRouter` |
| `0x12347F79` | `305430393` | `S -> C` | `ZonePlayerLoadResponse` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `7999B`: identity, pos, `#34/#43/#177` skills, `#35/#37` gear/bag, `#47 Stats`, `#48 actor_state`) — sent by `WorldPacketRouter` |
| `0x12346F35` | `305426229` | `S -> C` | `ZoneMorphUnlockListNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `22B`: `1000202, 2, 1000402, 1000002`) — sent by `WorldPacketRouter` |
| `0x12347F7E` | `305430398` | `S -> C` | `ZoneServerTimeStringNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `21B`: UTC timestamp string) — sent by `WorldPacketRouter` |
| `0x12346F5E` | `305426270` | `S -> C` | `ZoneGameplaySettingsNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `63B`: gameplay limits) — sent by `WorldPacketRouter` |
| `0x1234683A` | `305424442` | `S -> C` | `ZoneEquipmentLoadoutNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `354B`: weapon/armor GUIDs `#7,#8,#11..#14` + `#31` preset slots) — sent by `WorldPacketRouter` |
| `0x1234687B` | `305424507` | `S -> C` | `ZoneActiveSkillGroupNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `17B`: active weapon skill group IDs) — sent by `WorldPacketRouter` |
| `0x1234687A` | `305424506` | `S -> C` | `ZoneSkillListNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `812B`: `61` learned skills & ranks) — sent by `WorldPacketRouter` |
| `0x12346879` | `305424505` | `S -> C` | `ZoneSkillSummaryListNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `488B`: `61` skill IDs) — sent by `WorldPacketRouter` |
| `0x12346878` | `305424504` | `S -> C` | `ZoneActiveSkillBarNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `558B`: equipped hotbar skills & variant IDs) — sent by `WorldPacketRouter` |
| `0x12346F76` | `305426294` | `S -> C` | `ZoneMovementParamsNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `232B`: movement & camera physics speeds `650.0f`) — sent by `WorldPacketRouter` |
| `0x1234165C` | `305403484` | `S -> C` | `ZoneWeaponVisualSyncNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `12B`: weapon visual GUID) — sent by `WorldPacketRouter` |
| `0x1234165B` | `305403483` | `S -> C` | `ZoneWeaponVisualSyncNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `12B`: weapon visual GUID) — sent by `WorldPacketRouter` |
| `0x12341659` | `305403481` | `S -> C` | `ZoneEquipmentPresetTimersNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `72B`: reply to `0x12341658`) — sent by `WorldPacketRouter` |
| `0x12346F72` | `305426290` | `S -> C` | `ZoneTutorialFeatureUnlockNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `37B`: UI/action unlock IDs) — sent by `WorldPacketRouter` |
| `0x12344474` | `305415284` | `S -> C` | `ZoneEntityCombatStateNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `80–109B`: `#7 Transform` required non-zero caster pos, `#8 PositionOnly` aim/dash dest, `#10 ZoneDashMotion { duration_ms=270, destination }` verified on Precision Dash `1911937964` frames `[646]/[974]/[2073]` in `231357.pcapng`) — sent by `WorldPacketRouter` / `SkillExecutionEngine` |
| `0x12347A3B` | `305429051` | `S -> C` | `ZonePlayerUnlockPosNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `26B`: releases player transform post-load/cutscene) — sent by `WorldPacketRouter` |
| `0x12346F9E` | `305426334` | `S -> C` | `ZoneCutsceneStartNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `68B`: triggers `SNR_FI_CS_01_Nightmare` before `0x12346F73`) — sent by `WorldPacketRouter` |
| `0x12346F73` | `305426291` | `S -> C` | `ZoneCutsceneStopNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `24B`: clears `SNR_FI_CS_01_Nightmare`) — sent by `WorldPacketRouter` |
| `0x12346478` | `305423480` | `S -> C` | `ZoneTutorialStepNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `23–25B`: `1_Tutorial_FI_Combat_00` / `2_Tutorial_FI_Move_00` gameplay trigger) — sent by `WorldPacketRouter` |
| `0x12346D78` | `305425784` | `S -> C` | `ZoneWorldTimeScheduleNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `192B`: day/night & weather schedule intervals emitted at spawn) — sent by `WorldPacketRouter` |
| `0x12346F68` | `305426280` | `S -> C` | `ZoneNpcSpawnNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `115–170B`: nearby NPC spawns seeded from PostgreSQL `static_npc_spawns`) — sent by `WorldPacketRouter` |
| `0x12346F6A` | `305426282` | `C -> S` | *(24B encrypted cutscene finish/skip)* | Phase 5 | Observed at `16211ms` ending `SNR_FI_CS_01_Nightmare` -> emits unlock sequence in `WorldPacketRouter` |
| `0x12346E77` | `305426039` | `S -> C` | `ZonePlayerStatsUpdate` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `22–128B`: HP `#20/#22/#23`, MP `#24/#25`, Stamina `#26/#27`, `#98` stat deltas) — sent by `WorldPacketRouter` |
| `0x12347A7D` | `305429117` | `S -> C` | `ZoneMapEnterNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `48B` tutorial `20202` / `67B` open world `20212` transition) — sent by `WorldServer` |
| `0x12347A7E` | `305429118` | `C -> S` | *(empty, 0 bytes)* | Phase 5 | Verified zone-enter ACK (`11000`, sent on `20202` & `20212` entry) — handled in `WorldServer` |
| `0x12347A7F` | `305429119` | `C -> S` | *(empty, 0 bytes)* | Phase 5 | Verified map-loaded readiness ACK (`11000`, sent on `20202` & `20212` entry) — handled in `WorldServer` |
| `0x12346F78` | `305426296` | `S -> C` | `ZonePlayerAppearanceNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `376B`/`367B`: transform, `200B` `appearance_blob`, speed) — sent by `WorldServer` |
| `0x12347A70` | `305429104` | `S -> C` | `ZoneCurrentZoneNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `4B`: active zone `20202` / `20212`) — sent by `WorldServer` |
| `0x12347A73` | `305429107` | `S -> C` | `ZoneMapPreloadNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000` LZ4, `36B`: emitted prior to `0x12347A7D` on `20202 -> 20212` exit) |
| `0x12344C78` | `305417336` | `C -> S` | *(8B encrypted tick ping)* | Phase 5 | Observed every `3.0s` (`11000`, `84` frames) — answered by `0x12344C79` in `WorldServer` |
| `0x12344C79` | `305417337` | `S -> C` | `ZoneServerSyncPing` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `8B`: `#1 server_tick_us`) — sent by `WorldServer` |
| `0x12347F73` | `305430387` | `S -> C` | `ZoneServerFileTimePing` (`schemas/world.proto`) | Phase 5 | Verified `10.0s` keep-alive (`11000`, `10B`: `#1 filetime_utc`) |
| `0x12347F74` | `305430388` | `C -> S` | *(13B encrypted FileTime pong)* | Phase 5 | Verified `10.0s` client reply (`11000`, `24` frames in `231357.pcapng`; live server sends no reply) |
| `0x12347F60` | `305430368` | `C -> S` | *(0B leave/logout notice; `TODO: Unverified`)* | Phase 5 | Observed in `tcp_11000_20261206_013049.log` `~8s` before `0x12347F75` socket close; handled in `WorldPacketRouter` |
| `0x12347F75` | `305430389` | `C -> S` | *(0B disconnect notice; `TODO: Unverified`)* | Phase 5 | Observed in `tcp_11000_20261206_013049.log` immediately before TCP close; closes session cleanly in `WorldPacketRouter` |
| `0x12347F76` | `305430390` | `C -> S` | `ZoneNameCheckRequest` (`schemas/lobby.proto`) | Phase 4 / 5 | Observed encrypted tutorial name check (`11000`, `8B` `"Vaelor"` / `11B` `"Vaelor888"`) — handled in `WorldServer` |
| `0x12347F77` | `305430391` | `S -> C` | `ZoneNameCheckResponse` (`schemas/lobby.proto`) | Phase 4 / 5 | Verified (`11000`, `10B` `#1=7,#2="Vaelor"` / `11B` `#2="Vaelor888"`) — sent by `WorldServer` |
| `0x12347F68` | `305430376` | `C -> S` | `ZoneCharacterNameConfirmRequest` (`schemas/lobby.proto`) | Phase 4 / 5 | Observed encrypted tutorial name confirmation (`11000`, `11B`) — persists rename in `ICharacterRepository` |
| `0x12347F69` | `305430377` | `S -> C` | `ZoneCharacterNameConfirmResponse` (`schemas/lobby.proto`) | Phase 4 / 5 | Verified (`11000`, `13B`: `#2="Vaelor888", #4=1`) — sent by `WorldServer` |
| `0x12347A62` | `305429090` | `C -> S` | *(40–43B encrypted movement)* | Phase 5 | Observed continuous player walk/run (`11000`, `246` frames) — updates/echoes `0x12347A78` in `WorldServer` |
| `0x12347A78` | `305429112` | `S -> C` | `ZoneMoveSyncBroadcast` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `42–45B`, `594` frames: entity pos, velocity, yaw, speed) — sent by `WorldServer` |
| `0x12347A68` | `305429096` | `C -> S` | *(131–135B encrypted spline/jump)* | Phase 5 | Observed player jump/dash input (`11000`, `11` frames) — answered by `0x12347A69` |
| `0x12347A69` | `305429097` | `S -> C` | `ZoneSplineMoveBroadcast` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `104–134B`: trajectory keyframes & velocity) |
| `0x12347A7A` | `305429114` | `C -> S` | *(20–21B encrypted stop/turn)* | Phase 5 | Observed movement stop/facing (`11000`, `52` frames) — answered by `0x12347A7B` |
| `0x12347A7B` | `305429115` | `S -> C` | `ZoneEntityStopBroadcast` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `30–53B`: entity pos & final heading) |
| `0x12344A7D` | `305416829` | `S -> C` | `ZoneActorAttrTimerNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, actor attr/timer `1890502648`/`4239782034`) — sent by `WorldPacketRouter` |
| `0x12344A7A` | `305416826` | `S -> C` | `ZoneActorStateLinkNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, actor state link `1890989026`/`1890469704`/`1901294888`) — sent by `WorldPacketRouter` |
| `0x12344A7C` | `305416828` | `S -> C` | `ZoneActorStateRemoveNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, clears root/cutscene actor states `1891494238` `slot=40` & `1901294888` `slot=38` at `0x12346F6A` cutscene finish) — sent by `WorldPacketRouter` |
| `0x12346F6D` | `305426285` | `S -> C` | `ZoneNpcDeathStateNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `11B`: `#1 target_entity_id`, `#2={#4={#1=2}, #5=b""}` emitted on killing blow) — sent by `WorldPacketRouter` |
| `0x12346F18` | `305426200` | `S -> C` | `ZoneEntityRemoveNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `5B`: `#1 entity_id` despawn/remove emitted with `0x12346F6D`) — sent by `WorldPacketRouter` |
| `0x12346F55` | `305426261` | `S -> C` | `ZoneNpcKillCreditNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `#1 target`, `#2 killer`, `#3 cast_sequence`, `#4 effect_id`) — sent by `WorldPacketRouter` |
| `0x12346FB1` | `305426353` | `S -> C` | `ZoneTickMarkerNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, tick `261`/`279` + `GateTimestamp`) — sent by `WorldPacketRouter` |
| `0x12346FCE` | `305426382` | `S -> C` | `ZoneHudFlagsNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, HUD sync flags `tick=279`) — sent by `WorldPacketRouter` |
| `0x12344473` | `305415283` | `C -> S` | `ZoneActionOrSkillCastRequest` (`schemas/world.proto`) | Phase 5 | **Verified live decrypted payload:** `#2 base_skill_hash` (SkillSet wire hash), `#3 skill_hash` (cast variant `2*TLSkill.UID`), `#7 position`, `#8 target_position`, `#9 target_entity_id` (`1` unset, caster id self-cast, NPC id hostile target); `#1/#4/#13` unverified. Drives `0x12344474 -> 0x12346E77 -> 0x12344A7F -> 0x12344A7B -> 0x12344479 -> 0x1234443B -> 0x1234444A` |
| `0x12344457` | `305415255` | `C -> S` | `ZoneSkillTriggerRequest` (`schemas/world.proto`) | Phase 5 | **Verified live decrypted payload:** `#1 base_skill_hash` = basic-attack SkillSet base hash (`0x7100F280` Staff, `0x7119A84C` Greatsword); repeats while LMB/E held; also releases pending charged casts |
| `0x12344448` | `305415240` | `C -> S` | *(6B encrypted combat disengage/sheathe)* | Phase 5 | Observed ending combat stance (`8` frames live) — emits `0x1234443B` + `0x1234444A` |
| `0x12346F23` | `305426211` | `C -> S` | `ZoneTargetSelectRequest` (`schemas/world.proto`) | Phase 5 | **Verified live decrypted payload:** `#1 target_entity_id` (selected entity id; `1` clears target) — server locks/clears only this target and replies `0x12346F2E` |
| `0x12346F2E` | `305426222` | `S -> C` | `ZoneTargetSelectNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `11–19B`: `#1 source`, `#2 target`, `#3=2`, `#4 owner`, `#5=2`) — sent by `WorldPacketRouter` |
| `0x1234446C` | `305415276` | `S -> C` | `ZoneTargetRelationNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `7B`: `#1 entity_id`, `#2=2`) — sent by `WorldPacketRouter` |
| `0x12347A53` | `305429075` | `S -> C` | `ZoneNpcMoveToNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `28B`: NPC target position & facing; paired with `0x12347A78` using `sint32` zigzag `ZoneMoveVector`, `Speed=1000`, `MoveMode=0`, `UnknownField6=1`, and `0x12347A7B` stop on melee arrival, clamped via `data/nav/zone_20212_floor.json`) — sent by `WorldSimulationEngine` |
| `0x12344A7F` | `305416831` | `S -> C` | `ZoneSkillHitEffectNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `67–75B`: `#2 target`, `#3 attacker`, `#5/#8 damage`, `#9 remaining_hp`, `#15 skill_hash`) — sent by `WorldPacketRouter` / `WorldSimulationEngine` |
| `0x1234446E` | `305415278` | `S -> C` | `ZoneSkillExecSyncNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `28–29B`: `#1 entity_id`, `#2 sequence`, `#3 skill_hash`, `#4 target`, `#5 timer_ms`) — paired with `0x12344474` & `0x12344A7F` |
| `0x12344434` | `305415220` | `C -> S` | *(15B encrypted combat/weapon action; `TODO: Unverified`)* | Phase 5 | Observed in `124341.log` (`+678s`, `15B` encrypted) — routed post-cutscene to active weapon RMB skill (`1911937964` Greatsword / `1924544902` Longbow) when not paired with a recent `0x12344473` |
| `0x12344479` | `305415289` | `S -> C` | `ZoneSkillCooldownNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `20B`: combo/cooldown trigger emitted with `0x12344A7F`) — sent by `WorldPacketRouter` |
| `0x1234443B` | `305415227` | `S -> C` | `ZoneSkillInstanceEndNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `6–8B`: `#1 instance_hash`, `#2=1` sets `"Skill pending"` queue ON, `#2=0` omitted **clears** `"Skill pending"` per `231357.pcapng` `[315..316]` vs `[350..351]`) |
| `0x1234444A` | `305415242` | `S -> C` | `ZoneSkillCastEndNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `5–7B`: `#1 entity_id`, `#2=1` sets cast-pending ON, `#2=0` omitted **clears** cast-pending) |
| `0x12344436` | `305415222` | `C -> S` | *(0B weapon swap request)* | Phase 5 | Verified (`11000`, `0B` frames `[1247]/[2379]/[2406]` live) — toggles GS (`1897506892`) <-> Daggers (`1895118858`) and emits `0x12346878 + 0x12346F72 + 0x12344437` |
| `0x12344437` | `305415223` | `S -> C` | `ZoneReadyStatsReply` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `103B` weapon swap stat reply: `Flag6=2` GS / `Flag5=2` Daggers; note `2B` `#2 status_code=2` displays `"Target is out of line of sight"` in UE4 — do NOT emit on skill rejections; use `0x1234443B + 0x1234444A + 0x12346E77 + 0x12346F66 #2=1`) |
| `0x123474B4` | `305427636` | `S -> C` | `ZoneScheduleTimersNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, schedule reset timers reply to `0x123474B3`) — handled in `WorldPacketRouter` |
| `0x12346579` / `52` / `7F` | `—` | `S -> C` | `ZoneLeaderboardReply` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, replies to `[C2S] 0x12346578`/`51`/`7E`) — handled in `WorldPacketRouter` |
| `0x12346660` | `305425504` | `S -> C` | `ZoneStatusFlagNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, status byte `0x00` with `0x1234476A` / `0x12344974`) — handled in `WorldPacketRouter` |
| `0x12346F21` | `305426209` | `S -> C` | `ZonePlayerEntityReadyNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `#3=entity_id`, paired with `0x12346F78` post-`0x12347A7E`) — sent by `WorldPacketRouter` |
| `0x12344C68` | `305417320` | `C <-> S` | `ZoneSecurityTelemetryPacket` (`schemas/world.proto`) | Phase 5 | Observed (`11000`, `215B` `[S2C]` FlatBuffers blob; `407–1511B` `[C2S]` telemetry report, no reply) — handled in `WorldPacketRouter` |
| `0x12347D81` | `305429889` | `C -> S` | *(3–4B encrypted client state/swap notify; `TODO: Unverified`)* | Phase 5 | Observed on local `Y` WeaponSwap tests in `124341.log` (`+665s..+672s`) and `131835.log` — routed post-cutscene to `HandleWeaponSwap` alongside live `0x12344436` |
| `0x12347D85` | `305429893` | `C -> S` | *(118–119B encrypted runtime sync; `TODO: Unverified`)* | Phase 5 | Observed in `124341.log` (`+610s`) — logged cleanly at debug level in `WorldPacketRouter` |
| `0x1234789D` / `476A` / `6F0E..4974` | `—` | `S -> C` | *(0B readiness / UI sub-acks)* | Phase 5 | Verified (`11000`, 22 empty `[S2C]` readiness/LZ4 sub-acks from `231357.pcapng`) — emitted by `WorldPacketRouter` |
| `0x12346F26` / `0x12346F27` | `—` | `C -> S` | *(21–31B tutorial codex dialog open/close)* | Phase 5 | Verified (`11000`, `4x` each in `231357.pcapng`: `CD_Tutorial_DefenceAction_001`, `CD_Tutorial_DashPolymorph_001`, `CD_Tutorial_PCName_001`, `CD_Tutorial_Map_001`) — triggers `0x12346F66 (#2=1)` + `0x12346EED` in `WorldPacketRouter` |
| `0x12346EED` / `0x12346F25` | `—` | `S -> C` | `ZoneCodexDialogNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `#1 codex_id`) — emitted on `0x12346F27`, prop interact `0x1234717C`, and tutorial stage unlocks |
| `0x12346F7C` | `305426300` | `S -> C` | `ZonePropStateNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `#1 prop_entity_id`, `#2 state_name`, `#3 state_flag`: `FOS_OneState_FogWall_kLeave` on `8247672`, `FOS_Toggle_ForgeSlidingDoor_kOn` on `26683464`) |
| `0x12346F43` / `0x12346F7D` | `—` | `S -> C` | `ZonePropDespawnPrepareNotify` / `ZonePropDespawnNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `#1 prop_entity_id`, `#2 reason=1`) — despawns fog walls & tutorial props |
| `0x12346F7B` | `305426299` | `S -> C` | `ZoneEntityDespawnNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `#1 entity_id`, `#2=1`, `#3=1`) — corpse/entity cleanup |
| `0x12346F50` | `305426256` | `S -> C` | `ZoneCameraTriggerNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `#1 trigger_name`: `Cam_Trigger_Codex0_008_A/B`) |
| `0x12344454` / `0x1234445D` | `—` | `S -> C` | `ZoneAudioCueNotify` / `ZoneDialogScriptNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `#1 cue_name` / `#1 script_name`: `CS_FI_FD_NightmareBaseLight_Wall`, `DS_L01N_Codex_001_C01_*`) |
| `0x12346FAA` -> `0x12346FAB` | `—` | `C <-> S` | `ZoneMorphAckNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, Dash Morph equip `#2=1000202`) — handled in `WorldPacketRouter` |
| `0x12346FAC` -> `0x12346FAD` | `—` | `C <-> S` | `ZoneMorphAckNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, Glide Morph equip `#2=1000402`) — handled in `WorldPacketRouter` |
| `0x1234444F` -> `0x12344440` + `0x12346FD7` + `0x12346F36` | `—` | `C <-> S` | `ZoneMorphPhysicsNotify` + `ZoneMorphTransformNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `231357.pcapng` `[1619..1628]`): **Dash Morph (`Shift`) Activate** -> `0x12344440 (0B)` + `0x12346FD7 (1.35f, 1.0f)` + `0x12344A7B (1926950088 / 1900079508)` + `0x12346F36 (morph_id=1000202 wolf capsule)` |
| `0x12344441` -> `0x12344442` + `0x12346FD7` + `0x12346F36` | `—` | `C <-> S` | `ZoneMorphAckNotify` + `ZoneMorphTransformNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `231357.pcapng` `[1513..1524]`): **Dash Morph Cancel (Human)** -> `0x12344442 (#2=1000202)` + `0x12346F72 (6010 @ 2000ms)` + `0x12344A7C (1926950088 / 1900079508)` + `0x12346FD7 (0B)` + `0x12346F36 (morph_id=2 human)` |
| `0x12347A54` -> `0x12346FD6` + `0x12346F36` + `0x12347A55` | `—` | `C <-> S` | `ZoneGlideStartC2S` -> `ZoneGlidePhysicsNotifyS2C` + `ZoneGlideStartAckS2C` (`captures/talandre.pcapng`) | Phase 5 | Verified (`11000`, `talandre.pcapng` `[9635..9690]`, `[32933..32975]`): **Flying/Glide Morph Takeoff (Jump + Shift)** -> `0x12346FD6 (38B glide physics)` + `0x12344A7B (1926950088 / 1927613774 / 1890038162)` + `0x12346F36 (glide morph + #7 GlidePhysics)` + `0x12347A55` |
| `0x12347A57` / `0x12347A34` -> `0x12347A4A` + `0x12346FD6(0B)` | `—` | `C <-> S` | `ZoneGlideMoveSyncC2S` / `ZoneGlideLandC2S` -> `ZoneGlideEndNotifyS2C` (`captures/talandre.pcapng`) | Phase 5 | Verified (`11000`, `talandre.pcapng` `[12640..12670]`): **Flying/Glide Sync & Landing** -> `0x12347A4A` + `0x12344A7C` removals + `0x12346F72 (6008 @ 1254ms)` + `0x12346FD6 (0B)` + `0x12346F36 (morph_id=2 human)` |
| `0x12344443` -> `0x12344444` | `—` | `C <-> S` | `ZoneSkillChargeAck` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `62B` frame `[1287]->[1288]` in `231357.pcapng`: `#1 caster`, `#2 skill_hash`, `#3 seq`, `#8 WorldTransform`) — handled in `WorldPacketRouter` |
| `0x12346F91` -> `0x12346F92` | `—` | `C <-> S` | `ZoneCutsceneSyncAck` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, cutscene playback sync during `SNR_FI_CS_20_MeetYan` & `SNR_FI_CS_05_Barrack_B`) — handled in `WorldPacketRouter` |
| `0x12347178/7A/7C/7E` -> `7179/7B/7D/7F` | `—` | `C <-> S` | `ZonePropInteractReply` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, tutorial forge prop `26279418`, Kastleton Fountain `60648`, Waypoints `58834`/`118802`/`101244` `Open_Base_GD_B01`/`Open_Field_GD_A06`/`Open_Base_L04_B01`, Blue Portal `5706`, Herba Blue Teleporters `100092..101024`, & Grapple Pitons) — handled in `WorldPacketRouter` |
| `0x12347173` -> `717D` + `4462` + `4474` + `446E` | `—` | `C <-> S` | `ZoneHookInteractC2S` -> Grapple Piton zip (`captures/kastleton.pcapng`, `captures/talandre.pcapng`) | Phase 5 | Verified (`11000`, `FOS_Hook_Default` `1895888996u` & `FOS_Hook_higher` `1895884580u`) — handled in `WorldPacketRouter.Teleporters.cs` |
| `0x12346F77` / `0x12346F69` | `—` | `S -> C` | `ZonePropSpawnNotifyS2C` / `ZonePropStateFlagsNotifyS2C` (`captures/kastleton.pcapng`, `captures/talandre.pcapng`) | Phase 5 | Verified (`11000`, Kastleton Fountain `60648`, Waypoints `58834`/`118802`/`101244`, Blue Portal `5706`, Region Stone `154244`, 6 Herba Blue Teleporters `FOS_Toggle_L04_HerbaWayPoint_001/002/003_WP`, & 65 `FOS_Hook_*` pitons) |
| `0x12344462` / `0x12344463` | `—` | `S -> C` | `ZonePropChannelStartS2C` / `ZonePropChannelCompleteS2C` (`captures/kastleton.pcapng`) | Phase 5 | Verified (`11000`, Fountain & Grapple Piton channel bar start/complete) |
| `0x12347A30` -> `0x12347A31` | `—` | `C <-> S` | `ZoneEntityWarpNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `#1 entity_id`, `#2 WorldTransform`) — handled in `WorldPacketRouter` |
| `0x12347A42/44` -> `0x12347A43/45` + `7A6C` + `7A6D/7A79` | `—` | `C <-> S` | `ZoneWaypointTeleportPrepareResponse` / `ZoneWaypointTeleportExecuteResponse` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `captures/chatnoticeboard.pcapng` `[7386..7720]`): **World Map (`M`) Waypoint Fast-Travel** prepare (`7A42->7A43`), execute (`7A44->7A45` + `7A6C`), and warp arrival confirm (`7A6D->7A79`) |
| `0x12346F02` / `0x12346F03` -> `0x1234717F` + `0x12346FFC` | `—` | `S <-> C` | `ZoneRegionViewStartNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `captures/chatnoticeboard.pcapng` `[8169..8343]`): **Waypoint Stone `F` Unlock & Region View** (`#1 territory_fog_uid`, `#2 sequence_name`, e.g. `69` / `L04_RegionView_01_HerbaVillage`) + completion ack (`6F03 -> 717F + 6FFC`) |
| `0x1234677A/7C` -> `0x1234677B/7D` & `0x12347E52 -> 7E53` | `—` | `C <-> S` | `ZoneNoticeboardResponse` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, `captures/chatnoticeboard.pcapng` `[2368..2456]`, `[3626..3629]`): **Solisium Noticeboard / Special Shop Promotions** query (`677A->677B`), close (`677C->677D`), and board sync (`7E52->7E53`) |
| `0x1234446F` / `0x1234443C` | `—` | `S -> C` | Friendly Town NPC Dialogue start/end (`captures/chatnoticeboard.pcapng`) | Phase 5 | Verified (`11000`, `captures/chatnoticeboard.pcapng` `[4557]`, `[4578]`): `#2 dialog_key` (e.g. `D_G_F_Y_Guard_068`) start + end close |
| `0x1234177A/71/70/7C/7D/7E/7F` | `—` | `S -> C` | `ZoneQuestLifecycleNotify` / `ZoneQuestStepNotify` / `ZoneQuestStepProgressNotify` (`schemas/world.proto`) | Phase 5 | Verified (`11000`, Tutorial quest `7015825462339568901` & Open World quest `7015827489580451970`) — emitted by `WorldPacketRouter` & `WorldSimulationEngine` |
| `0x1234427B` | `305414779` | `C -> S` | *(12B client map marker/codex notify; `TODO: Unverified`)* | Phase 5 | Observed `5x` in `231357.pcapng` — logged cleanly at debug level in `WorldPacketRouter` |

---

## Handshake & Session State Transitions

```mermaid
stateDiagram-v2
    [*] --> Disconnected
    Disconnected --> Bootstrap: "HTTP bootstrap / launcher config (Phase 2)"
    Bootstrap --> Auth: "Login & session token handshake (Phase 3)"
    Auth --> ServerList: "Retrieve world/server list (Phase 3)"
    ServerList --> CharacterSelect: "Gateway connect & character list (Phase 4)"
    CharacterSelect --> EnterWorld: "Character select / enter world request (Phase 5)"
    EnterWorld --> InWorld: "Zone spawn & 20Hz simulation sync (Phase 5)"
    InWorld --> Disconnected: "Logout / disconnect"
```

### State Transition Table

| Current State | Trigger / Endpoint / Opcode | Next State | Service | Status |
| :--- | :--- | :--- | :--- | :--- |
| `Disconnected` | `GET /win/{guid}/{def,pef}.ec{.key}` (`lagavulin.ncsoft.com`) -> `GET /MobileAppConfigSdk/app/{key,policy}` (`mobileappconfig.g.nc.com`) | `Bootstrap` | `LibertyCore.ControlApi` | `Verified & cached offline (Phase 2 complete)` |
| `Bootstrap` | `PUT /deviceinfo/...` -> `GET /geolocations/v1.0/me` -> `POST /sessions/v1.0/{login_sessions;token,sessions}` -> `GET /account/v1.0/me/{user_credentials,Country}` -> `GET/PUT /storage/...` (`api.g.nc.com`) | `Auth` | `LibertyCore.ControlApi` | `HTTP login, account profile, and cloud storage handlers implemented; TL.exe reaches Title Screen (Phase 3)` |
| `Auth` | `POST /sessions/v1.0/authn_token` -> TCP `0x1234F65D -> 0x1234F65E` (`GateWorldListResponse`) -> `0x1234F661 -> 0x1234F658` (`GateAuthResponse`) -> `0x1234F635->36`, `0x1234F628->29` | `ServerList` | `LibertyCore.ControlApi` / `LibertyCore.Gateway` | `Verified from tcp_10000.pcapng and implemented bidirectionally in PacketRouter (Phase 3 complete)` |
| `ServerList` | `0x1234F65A` -> `0x1234F65B` + `0x1234F65E` -> `0x1234F653` -> `0x1234F654` -> Lobby `0x1234F601/04/50`, `0x1234F612 -> 0x1234F613 + 0x1234F65E`, `POST /mobile_warehouse/v1.0/my/items` | `CharacterSelect` | `LibertyCore.Gateway` / `LibertyCore.Shared` / `LibertyCore.ControlApi` | `Character list, EF Core PostgreSQL + JSON character persistence, CreateCharacter (0x1234F612->13), and warehouse route implemented (Phase 4; deletion & 0x1234F651 S2C await live capture)` |
| `CharacterSelect` | `0x1234F622` (`EnterWorld`) -> `0x1234F623` -> `0x1234F625(#2=1)` -> `0x1234F626` (`WorldTransferInfo`) -> `0x1234F62F` -> TCP `:11000` (`0x12347F78 -> 0x12347F6F`) | `EnterWorld` | `LibertyCore.Gateway` -> `LibertyCore.World` | `Verified in 231357.pcapng and implemented across Gateway (:10000) & World (:11000 / :11003 probe)` |
| `EnterWorld` | `S2C 0x12347F79` + `0x12347A7D` + `0x12346F78` + `0x12347A70` -> `C2S 0x12347A7E/7F` -> Open World (`zone_id=20212`) & movement (`0x12347A62->78`, `0x12347A7A->7B`) | `InWorld` | `LibertyCore.World` | `Unified port 11000 World TCP server, LZ4 batch framing (`0x12343987`), player spawn, naming (`0x12347F76/77/68/69`), zone transition, movement sync, and verified SRP/RC4 C2S stream decryption implemented (Phase 5)` |
