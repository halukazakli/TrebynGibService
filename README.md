# TrebynGibService

Bridge between customer IFS Cloud installations (TREBYN component) and the GIB
e-Beyanname REST API. IFS acts as the integrator: only this service, running on
the IFS server whose static IP GIB has authorized, talks to GIB. Customer IFS
installations call this service instead.

The bridge is deliberately thin. IFS builds every GIB request itself; the bridge
authenticates the customer, checks which taxpayer it may file for, adds the
integrator credentials and passes the call through unchanged. New GIB tabs or
fields need no change here.

## API

`POST /api/gib` with HTTP Basic credentials of a configured client:

```json
{
  "method": "DELETE",
  "path": "/kdv1/beyanname/toplu/kismiSil",
  "taxpayerId": "8600897228",
  "body": { "beyannameId": "467735", "sekmeAdi": "MATRAH" }
}
```

`path` is the GIB API path (with query string, if any). Once GIB has been reached
the answer is always HTTP 200, carrying GIB's own status and body:

```json
{ "status": 422, "body": { "messages": { "errorMessages": [ ... ] } } }
```

When GIB answers with a file (`application/pdf`, `application/octet-stream`,
`image/*`, e.g. `GET /kdv1/beyanname/pdf`) the body carries it base64 encoded:

```json
{ "status": 200, "body": { "contentType": "application/pdf", "fileName": "...", "base64": "JVBERi0x..." } }
```

Bridge errors use other status codes: 401 unknown client, 403 taxpayer not allowed
for the client, 400 invalid or disabled request, 502 GIB not reachable.

### Reference data

Paths under `/reference/` (method `GET` only) are answered by the bridge itself.
The bridge reads GIB's reference data in the background (shortly after start, then
every `Bridge:ReferenceRefreshHours`, default 6) and turns GIB's per-declaration
formats into one format. A failed refresh keeps the last good data; with
`Bridge:ReferenceDataPath` set it also survives a restart. Customer IFS
installations refresh their own tables from it once a day with one call:

```json
{ "method": "GET", "path": "/reference/bundle?known=taxOffices:791B1867A5BFC8E1,codes/KDV1:416EDB7DCB7637C2", "taxpayerId": "8600897228" }
```

```json
{ "status": 200, "body": { "data": {
    "generatedAt": "2026-11-26T12:00:00Z",
    "sources": {
      "taxOffices": { "fetchedAt": "...", "hash": "791B1867A5BFC8E1", "unchanged": true, "error": null, "items": null },
      "countries":  { "fetchedAt": "...", "hash": "698700E98DE7230D", "unchanged": false, "error": null, "items": [ { "code": "013", "name": "..." } ] },
      ...
    },
    "packages": [ { "format": "TREBYN_METADATA_PACKAGE", "declarationTypeCode": "KDV1", "packageVersion": 3, ... } ] } } }
```

`known` lists the hashes IFS already has: those sources come without items, so a
daily call is a few KB unless something changed (the full bundle is ~900 KB). Items
are sorted, so the same data always has the same hash. `error` is the last failed
refresh of a source (its last good items are still served). A single source can
also be read on its own, e.g. `/reference/taxOffices` or `/reference/codes/KDV1`.

| Source | GIB path | Items |
|---|---|---|
| `taxOffices` | `/kdv1/common/vergi-dairesi` | `code`, `name` |
| `countries` | `/kdv1/ulke` | `code`, `name` |
| `districts` | `/kdv1/ilIlce` | `code`, `name`, `provinceCode`, `provinceName` |
| `versions/{KDV1\|KDV2\|MUHSGK}` | `/<type>/beyanname/versiyonlar` (KDV2: `/kdv2/beyanname/4017/versiyonlar`) | `taxCode` (MUHSGK only), `version`, `validFrom`, `validTo`, `active` |
| `codes/{KDV1\|KDV2}` | `/kdv1/referansAlan`, `/kdv2/referansAlan/4017` | `category`, `code`, `name`, `validFrom`, `validTo` |
| `rates/{KDV1\|KDV2}` | `/kdv1/referansAlanOran`, `/kdv2/referansAlanOran/4017` | `category`, `code`, `rate`, `validFrom`, `validTo` |
| `codes/MUHSGK/<list>` (21 lists) | `/muhsgk/enum/<list>`, e.g. `eksik-gun-neden` | as `codes`, `category` = list name |
| `professions/MUHSGK` | `/muhsgk/meslek-kod/tum-meslek-kodlari` | `code`, `name` |
| `sgkProvinces/MUHSGK`, `sgkDistricts/MUHSGK` | `/muhsgk/sicil/il`, `/muhsgk/sicil/tum-ilceler` | `code`, `name` (`provinceCode`) |

**Metadata packages.** What GIB does not serve - declaration types, tabs, sections,
fields, our own code lists, setup templates - we publish ourselves: one
`<type>.json` per declaration type in `Bridge:PackagePath` (`/app/packages`, mounted
from `./packages`, writable for uid 1654). Each needs `"format": "TREBYN_METADATA_PACKAGE"`,
`declarationTypeCode` and `packageVersion`; IFS applies a package when its version
is newer than the one it has.

The IFS installation our metadata is maintained in is the client with
`MetadataMaster: true` (`Bridge__Clients__N__MetadataMaster=true`). Only it may use
`/reference/packages`: `GET` lists the published versions, `POST` with a package as
`body` publishes it (its version must exceed the published one; 409 otherwise).
The bundle tells every client whether it is the master (`client.metadataMaster`);
the master IFS shows "Publish Metadata Package" and does not apply packages itself.

`GET /health` returns `"OK"` without credentials (process is up).

`GET /health/gib[?taxpayerId=...]` (client credentials needed) makes one read-only
GIB call (`GET /kdv1/beyanname/versiyonlar`) with the integrator credentials and
returns 200 when GIB accepts it, 503 otherwise. Use it after installing on a new
server: `publicIp` is the address this server reaches the internet with - the one
GIB must have authorized - and `gibStatus` / `gibAnswer` show what GIB said.

```bash
curl -u ifs-dev:<secret> http://<host>:8080/health/gib
```

Opening the same address in a browser works too: it asks for the client id and
secret.

```json
{ "gibReachable": true, "gibStatus": 200, "elapsedMs": 412,
  "endpoint": "/kdv1/beyanname/versiyonlar", "gibAnswer": "{...}",
  "error": null, "publicIp": "203.0.113.10" }
```

## Configuration

| Setting | Meaning |
|---|---|
| `Gib:BaseUrl` | GIB API root, e.g. `https://ebeyanpreprodapi.gib.gov.tr` |
| `Gib:Token` | Integrator bearer token. **Secret** - never put it in appsettings files. |
| `Gib:Channel`, `Gib:Integrator` | `CHANNEL` / `ENTEGRATOR` headers sent to GIB |
| `Gib:ProbeTaxpayerId` | Taxpayer used by `/health/gib` when the call gives none (default: the client's first taxpayer) |
| `Gib:PublicIpEchoUrl` | Service `/health/gib` asks for this server's public IP (`https://api.ipify.org`); empty disables |
| `Bridge:Clients` | Customer installations: `Id`, `SecretSha256` (hex SHA-256 of the secret), `TaxpayerIds` (`"*"` = any), `Enabled` |
| `Bridge:AllowedPathPrefixes` | Only these GIB paths are forwarded |
| `Bridge:BlockedPathFragments` | Refused paths; `Development` blocks `onayla` so tests can never approve a declaration |
| `Bridge:LogBodies` | Log request/response bodies (taxpayer data - off in production) |
| `Bridge:ReferenceRefreshHours` | Hours between background refreshes of the reference data (default 6; 0 turns it off) |
| `Bridge:ReferenceDataPath` | Folder the reference data is also kept in, so it survives a restart (compose: `/app/data` volume) |
| `Bridge:PackagePath` | Folder of the metadata packages (default `/app/packages`) |
| `Bridge:Clients:N:MetadataMaster` | `true` for the IFS our metadata is maintained in (publishes packages) |
| `ConnectionStrings:Bridge` | PostgreSQL of the clients and the request log (compose: `trebyn-db`, password `DB_PASSWORD` in `.env`). Empty: clients from `Bridge:Clients`, no request log |
| `Bridge:ClientRefreshSeconds` | Seconds before the clients are read from the database again (default 30) |
| `Bridge:RequestLogRetentionDays` | Days the request log is kept (default 90) |
| `Bridge:TrustedProxyNetworks` | Proxies whose `X-Forwarded-For` is believed for the static-IP rule (default `172.16.0.0/12`, the bridge's nginx) |

On the server, give secrets as environment variables (`Gib__Token`,
`Bridge__Clients__0__SecretSha256`, ...). Locally use user secrets:

```powershell
dotnet user-secrets set "Gib:Token" "<token>" --project src/TrebynGibService
dotnet user-secrets set "Bridge:Clients:0:Id" "ifs-dev" --project src/TrebynGibService
dotnet user-secrets set "Bridge:Clients:0:SecretSha256" "<hash>" --project src/TrebynGibService
dotnet user-secrets set "Bridge:Clients:0:TaxpayerIds:0" "8600897228" --project src/TrebynGibService
```

Hash of a client secret:

```powershell
$s = "<secret>"; ([System.BitConverter]::ToString([System.Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($s)))).Replace("-", "")
```

## Clients and the admin panel

With a database the clients are maintained in the **TrebynAdmin** panel
([TrebynAdmin](https://github.com/halukazakli/TrebynAdmin), local network only): client
ID and secret (only its SHA-256 is stored), VKN/TCKN list, active or not, static IPs
with an on/off rule, and the metadata master. The bridge re-reads them every 30
seconds. Every call is written to `request_log` (client, taxpayer, path, bridge and
GIB status, duration, size, address, error) for the panel's monitor. At the first
start on an empty database the clients of `Bridge:Clients` are taken over once.

## IFS side

IFS calls the bridge through the IFS Connect REST service `TREBYN_GIB_BRIDGE`
(see `TrebynGibService.plsql` in the TREBYN component). Its routing address points
to `https://<bridge-host>/api/gib` with Basic authentication using the client's
`Id` and secret.

## Docker (Linux server)

The image is published on Docker Hub as `ifsturkey/trebyn-gib-service`
(tags `latest` and versions such as `1.0.0`). On the server only `compose.yaml`
and a filled-in `.env` are needed:

```bash
git clone https://github.com/halukazakli/TrebynGibService.git && cd TrebynGibService
cp .env.example .env        # fill in token and clients; .env is not committed
docker compose pull && docker compose up -d     # IMAGE_TAG=1.0.0 in .env pins a version
curl http://localhost:8080/health
curl -u <client-id>:<secret> http://localhost:8080/health/gib
```

To build locally instead: `docker compose up -d --build`. Publishing a new version:

```bash
docker build -t ifsturkey/trebyn-gib-service:<version> -t ifsturkey/trebyn-gib-service:latest .
docker push ifsturkey/trebyn-gib-service:<version> && docker push ifsturkey/trebyn-gib-service:latest
```

The container listens on plain HTTP 8080 and runs as a non-root user. The image
has a Docker HEALTHCHECK on `/health`. Logs: `docker compose logs -f`.

### HTTPS

IFS Connect must call the bridge over HTTPS. `compose.tls.yaml` adds an nginx
TLS proxy on port 443 (`nginx.conf`) and limits plain HTTP 8080 to the server
itself:

```bash
mkdir certs
cp <full-chain>.crt certs/tls.crt && cp <private-key>.key certs/tls.key   # PEM, key unencrypted
chmod 750 certs && chmod 640 certs/tls.key
echo 'COMPOSE_FILE=compose.yaml:compose.tls.yaml' >> .env
docker compose up -d
curl https://<bridge-host>/health
```

`tls.crt` must hold the whole chain as issued (leaf first): nginx sends it
unchanged, which older Java trust stores need for cross-signed roots. To renew,
replace the two files and run `docker compose restart tls-proxy`.

## Build and test

```powershell
dotnet test
dotnet run --project src/TrebynGibService --launch-profile http
```

Requires the .NET 10 SDK.
