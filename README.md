# Intellifer Hub

Support hub that turns customer messages from **WhatsApp** (via OpenWA) and **Gmail** into **Plane** intake tickets, using **Odoo** to recognise the client and their project, and keeps the customer informed on the channel they used.

What happens to a message:

1. It is stored in the hub's own Postgres database (deduplicated, sender normalised: phones to E.164, emails lowercased).
2. The hub waits until the conversation is quiet (WhatsApp: 2 minutes, email: no wait), then reads the whole burst of messages together.
3. If they read like a bug or error report, and the sender is an Odoo **client contact** whose **client project** matches a Plane project (by name or code), **one** intake item is opened in that Plane project with every message and every image. Otherwise the messages are skipped and the reason is recorded.
4. The customer gets a reply with the ticket number (e.g. `PLANE-12`), in the same Gmail thread or WhatsApp chat.
5. Later messages in the conversation are added to the ticket as comments. A new ticket is opened when the previous one is closed or has been idle for 24 hours.
6. When the ticket changes status in Plane (accepted, backlog, to do, in progress, done, cancelled, declined, duplicate) the customer gets an update.

The hub only reads from Odoo. In Plane it only creates intake items, comments and attachments.

## Deploy on a server

Needs a Linux server with Docker Engine and the Docker Compose plugin (`docker compose`), and outbound internet access (Plane, Odoo, Google, WhatsApp, NuGet).

1. Copy the project folder to the server, **including `.env`** (it holds the Gmail token, Odoo and Plane keys, and the WhatsApp session key). Keep `.env` private: `chmod 600 .env`.
2. Run:

   ```bash
   chmod +x deploy.sh
   ./deploy.sh
   ```

`deploy.sh`:

- checks Docker and Docker Compose,
- creates `.env` from `.env.example` if there is none,
- replaces any `dev-only-…` or too-short secrets with random 40-character ones (the WhatsApp gateway needs at least 32),
- sets a random database password on a fresh install (an existing database keeps its password),
- **checks which ports are already in use** on the server (listening sockets and other containers' published ports) and moves the hub's ports up to the next free one, writing them to `.env` (`HUB_API_PORT`, `HUB_DB_PORT`, `OPENWA_PORT`); ports held by the hub's own containers count as free,
- builds (retrying on network errors), starts the hub, and waits until the API is healthy.

Options:

| Command | Does |
| --- | --- |
| `./deploy.sh --check` | Only the checks: picks ports and fills secrets in `.env`, starts nothing. |
| `./deploy.sh` | Build and start the API, worker and database. |
| `./deploy.sh --with-whatsapp` | Also start OpenWA (see the warning under *Link WhatsApp*). |

Run `./deploy.sh` again after copying new code: it keeps the existing secrets, password and ports.

### Windows server with Docker inside WSL

Run `deploy.sh` and the `docker compose` commands **inside WSL**. The project folder `C:\IntelliferSupport` is `/mnt/c/IntelliferSupport` there. Under WSL, `deploy.sh` also checks the ports Windows programs already use, because WSL forwards the hub's ports to Windows' `localhost`.

Windows does not start WSL by itself, and WSL stops when nothing is attached to it. Pick one way to keep WSL and Docker running; Docker then restarts the hub's containers (`restart: unless-stopped`):

- **At sign-in (no admin, no password stored).** Run once, in normal PowerShell, as the user that owns the WSL distribution:

  ```powershell
  powershell -ExecutionPolicy Bypass -File C:\IntelliferSupport\windows\install-signin-start.ps1 -StartNow
  ```

  It adds a hidden launcher to that user's Startup folder. The hub runs while that user is signed in: locking the screen is fine, signing out stops it until the next sign-in. Remove it with `-Uninstall`.

- **At boot, before anyone signs in (admin once, stores that user's password).** In PowerShell **as Administrator**:

  ```powershell
  powershell -ExecutionPolicy Bypass -File C:\IntelliferSupport\windows\install-autostart.ps1
  ```

Use one or the other, not both.

| To | Run inside WSL, in `/mnt/c/IntelliferSupport` | After a reboot |
| --- | --- | --- |
| Turn the hub off | `docker compose --profile openwa stop` | stays off |
| Turn it back on | `docker compose --profile openwa start` | comes back by itself again |
| Update after `git pull` | `./deploy.sh --with-whatsapp` | comes back by itself |

All ports are published on `127.0.0.1` only. To reach the API from outside the server, put a reverse proxy (nginx, Caddy) with HTTPS in front of `HUB_API_PORT`, or set `HUB_API_BIND=0.0.0.0` only on a private network.

In the commands below, `API` is `http://127.0.0.1:<HUB_API_PORT>` and `OWA` is `http://127.0.0.1:<OPENWA_PORT>` (8080 and 8081 unless `deploy.sh` moved them).

## Link WhatsApp

The WhatsApp gateway is [OpenWA by rmyndharis](https://github.com/rmyndharis/OpenWA) (`ghcr.io/rmyndharis/openwa:0.29.1`, default engine, SQLite). It is unofficial; WhatsApp can rate-limit or ban the number, so use a dedicated support number.

The hub's worker creates the gateway session (`WA_SESSION_NAME`, default `support`) and its webhook to the hub by itself. The login is kept in the `openwa-data` volume, and the gateway reconnects it after any restart, so a number is linked **once**.

Link it (`$HUB_API_KEY` from `.env`):

```bash
./deploy.sh --with-whatsapp
HUB_API_KEY=$(grep '^HUB_API_KEY=' .env | cut -d= -f2-)
curl -s -X POST -H "X-Api-Key: $HUB_API_KEY" API/api/whatsapp/link
```

- With `WA_LINK_PHONE` set in `.env` (digits, country code first, e.g. `91XXXXXXXXXX`) the answer has a `pairingCode`: on the phone open **WhatsApp → Settings → Linked devices → Link a device → Link with phone number instead** and enter it.
- `…/api/whatsapp/link?phone=91XXXXXXXXXX` uses another number; `…/api/whatsapp/link?qr=true` returns a QR code instead. The QR can also be scanned from the gateway's dashboard at `http://127.0.0.1:<OPENWA_PORT>` (sign in with `WA_API_KEY`).

Check: `curl -s -H "X-Api-Key: $HUB_API_KEY" API/api/whatsapp` shows `"status":"ready"`, and `API/health/openwa` returns 200.

If the phone says *"Can't link new devices right now"*, WhatsApp is rate-limiting the number: wait a few hours before trying again.

To unlink (for example to change the number): `curl -s -X POST -H "X-Api-Key: $HUB_API_KEY" API/api/whatsapp/logout`, then link again.

## Connect Gmail

The Gmail refresh token is created once, on a machine with a browser, with the consent tool:

1. In Google Cloud: enable the Gmail API, create an OAuth client of type **Desktop**, and add the mailbox as a test user. The scope is `gmail.modify` (read, label, send replies).
2. Put `GMAIL_CLIENT_ID`, `GMAIL_CLIENT_SECRET` and `GMAIL_ACCOUNT` (the support address) in `.env`, then run `dotnet run --project src/Intellifer.Hub.Tools.GmailConsent` and sign in as the support mailbox.
3. Put the printed `GMAIL_REFRESH_TOKEN` in `.env` and restart the worker (`./deploy.sh`).

While the Google app's consent screen is in **Testing**, the refresh token expires after 7 days. Publish the app (or use a Workspace internal app) for a token that lasts.

The worker polls the mailbox every 45 seconds, labels stored mail `Support`, and skips mail the mailbox sent itself.

### Encrypted email (S/MIME)

Clients can send encrypted email to the support address: either the whole email encrypted, or an ordinary email with an `smime.p7m` attachment (whatever type it is labelled with). The attachment may be binary or base64; it may hold an email, plain text or a file. The hub decrypts it with the support mailbox's certificate and private key, then treats it like any other email: the same Odoo client check, keywords, Plane ticket and status replies. Replies are sent unencrypted.

1. Keep the `.pfx` in a folder on the server, e.g. `C:\certs` (by default the hub uses a `certs` folder next to `docker-compose.yml`). Never commit it.
2. In `.env`: `SMIME_CERTS_DIR=/mnt/c/certs` (that folder as WSL sees it), `SMIME_PFX_PATH=/certs/<file>.pfx` (always `/certs/`: that is the folder inside the hub) and `SMIME_PFX_PASSWORD=<its password>` (in single quotes if it contains `$`).
3. Run `./deploy.sh`.

**Encrypted email has its own rules.** No keyword check, no waiting for the conversation to go quiet, and the sender does not have to be an Odoo client contact. Each encrypted email is its own conversation, even when Gmail puts several in one thread. Encrypted email the support address sends to itself is read too (other mail from the mailbox itself is skipped). Its files go to the verification API (below); **only when the API accepts them (2xx)** is an intake created, always in `ENCRYPTED_MAIL_PLANE_PROJECT` (`IDP Crane`), with the text of `verification.txt` (`ENCRYPTED_MAIL_BODY_FILE`, a word in the file name) and the API's response as its description, and `mtc.pdf` attached (`ENCRYPTED_MAIL_ATTACH_FILES`, words in file names, comma-separated). The employees assigned to that project in Odoo are told, and the sender gets the usual acknowledgement and status updates. No intake is created when the email cannot be decrypted, has no files, or the API refuses them; the reason is kept on the message (`plane_error`).

**Files go to an API.** The files of each decrypted email are uploaded together, in one request, to `ENCRYPTED_MAIL_API_URL` (query string included):

```
POST http://192.168.1.13:8090/api/verify-false-negatives?format=json
Content-Type: multipart/form-data   (each file in its own field, with its name and type)
X-Hub-Email-Id: <Gmail id of the email, the same on every retry>
X-Api-Key: <ENCRYPTED_MAIL_API_KEY>   (header name from ENCRYPTED_MAIL_API_KEY_HEADER; left out when no key is set)
```

`ENCRYPTED_MAIL_API_FILES` says which file goes in which field, by a word in the file name: `bom_file=bom,verification_result_file=verification,tc_extracted_file=tc_extracted` (the default). Every field needs exactly one file; otherwise the email is not sent and the reason is kept. Files no field asks for are left out.

The API's status and response body are kept (up to 100,000 characters) on each file and shown by `GET /api/emails/encrypted`. A 2xx answer counts as done and the stored files are deleted. A 5xx, 408 or 429 answer, a timeout (`ENCRYPTED_MAIL_API_TIMEOUT_MINUTES`, 20 minutes) or no answer is retried with backoff (1 minute, doubling, at most 2 hours apart, 10 tries). Any other answer (a 4xx) is kept as a refusal and not retried. Until `ENCRYPTED_MAIL_API_URL` is set, files wait in the `encrypted_mail_files` queue.

**Check it by hand** (inside the running worker; changes nothing: no tickets, no database, no labels):

```bash
# the API's endpoints and their upload fields, read from its /openapi.json
docker compose exec hub-worker dotnet Intellifer.Hub.Worker.dll --check-encrypted --show-api
# find encrypted emails (default search: filename:p7m newer_than:30d), decrypt them, upload their files, show the API's answers
docker compose exec hub-worker dotnet Intellifer.Hub.Worker.dll --check-encrypted
docker compose exec hub-worker dotnet Intellifer.Hub.Worker.dll --check-encrypted --query "subject:alert newer_than:2d" --no-upload
```

This also works for email the hub itself ignores, such as one the support address sent to itself.

To run the **real** flow for encrypted email that arrived before the hub could read it (API upload, intake, team notification), add `--process` with a `--query` that finds only those emails:

```bash
docker compose exec hub-worker dotnet Intellifer.Hub.Worker.dll --check-encrypted --query 'subject:"CRANE relay package 14800"' --process
```

List encrypted emails, newest first, with whether each was decrypted, the reason if not, the client and the Plane ticket:

```bash
curl -s -H "X-Api-Key: $HUB_API_KEY" "API/api/emails/encrypted?take=20"
curl -s -H "X-Api-Key: $HUB_API_KEY" "API/api/emails/encrypted?failed=true"   # only the ones that could not be decrypted
```

The `.cer` is the public half: it is what the client encrypts with, so it stays with them. Signed content inside is unwrapped but the signature is not checked. Email that cannot be decrypted is stored with the reason as its text and logged as an error (`docker compose -p intellifer logs hub-worker | grep -i decrypt`).

## Connect Odoo

`ODOO_URL`, `ODOO_DB`, `ODOO_LOGIN`, `ODOO_API_KEY` in `.env`. The hub uses Odoo's standard `/jsonrpc` endpoint and only reads:

- `client.contact` — name, company, email, alternate email, phone, projects (`project_ids`);
- `project.project` — name and assigned employees;
- `hr.employee` — name and **work** mobile, phone and email (private fields are never read).

Check a sender: `curl -H "X-Api-Key: $HUB_API_KEY" "API/api/customers/lookup?channel=Email&sender=someone@example.com"` (`channel=WhatsApp` with a phone number also works).

Check who is told about a project's new intake items: `curl -H "X-Api-Key: $HUB_API_KEY" "API/api/team?project=Support Test"`.

## Connect Plane

`PLANE_URL`, `PLANE_API_KEY`, `PLANE_WORKSPACE_SLUG` in `.env`; turn on **Intake** in each Plane project that should receive tickets.

An Odoo client project links to the Plane project whose name or identifier equals the Odoo project's name or code (case, spaces and punctuation ignored). New Plane projects are picked up within 5 minutes. For names that differ: `PLANE_PROJECT_MAP=Odoo name=PLANEIDENTIFIER,…`.

See every link: `curl -H "X-Api-Key: $HUB_API_KEY" API/api/plane/check`.

## Errors from apps

Apps on the server report errors to the hub; they become intake items in Plane, and the employees assigned to that project in Odoo are told (`PLANE_NOTIFY_TEAM`, `PLANE_TEAM_CHANNELS`). Nothing has to be registered first.

```bash
curl -s -X POST -H "Content-Type: application/json" http://127.0.0.1:<HUB_API_PORT>/api/errors -d '{
  "projectName": "Support Test",
  "controller": "DataParserController",
  "method": "ExtractTables",
  "errorMessage": "Object reference not set to an instance of an object.",
  "stackTrace": "at IFRMTC.Controllers.DataParserController...",
  "timestamp": "2026-11-23T07:45:00Z"
}'
```

- **`projectName` picks the project**: matched to a Plane project by name or identifier (case, spaces and punctuation ignored; `PLANE_PROJECT_MAP` for names that differ, e.g. `KSBMERGERMTC_SERVER=KSB`). Intake must be on in that Plane project. The same name finds the project's employees in Odoo.
- `projectName` and `errorMessage` are required; `controller`, `method`, `stackTrace` and `timestamp` (ISO 8601) are optional. The answer is `202 Accepted` straight away.
- **One ticket per project per minute.** After the first report of a project the hub waits `APP_ERROR_BATCH_SECONDS` (60) for more:
  - the same error again (same project, controller.method and message, numbers and ids ignored) is **counted** ("Reported 3 times");
  - other errors of the same project are **combined into that one ticket**, each with its own section;
  - errors of other projects get **their own tickets**.
- Title: `[Error] Support Test / DataParserController.ExtractTables – 2026-11-23 13:15 (UTC+05:30)`, or `[Error] Support Test – 3 different errors – …` when several were combined.
- The same error again within `APP_ERROR_REPEAT_MINUTES` (60) after its ticket is only counted; a project gets at most `APP_ERROR_MAX_TICKETS_PER_HOUR` (30) error tickets an hour, more are stored and skipped.
- The hub port only listens on the server itself (`HUB_API_BIND=127.0.0.1`). To require a key anyway, set `APP_ERROR_KEY` and send it as the `X-App-Key` header.
- From a Docker container on the same server: join the `intellifer` network and use `http://hub-api:8080/api/errors`.

Look at recent app errors:

```bash
docker compose -p intellifer exec hub-db psql -U intellifer -d intellifer_hub -c \
  "select project, source, occurrences, plane_state, plane_sequence_id, left(plane_error,80)
   from app_error_reports order by received_at desc limit 10;"
```

## Reports from Intellifer Insights

Insights posts each person's end of day, week, month or year report to the hub, which forwards it **to that person only**: an email with the PDF attached, and the summary with the PDF on WhatsApp when Odoo has a work phone for their work email.

1. Make a shared secret (`openssl rand -hex 32`). Put it in the hub's `.env` as `INSIGHTS_SECRET` and in Insights as `Reports__HubSecret`, then run `./deploy.sh`.
2. Set `Reports__HubUrl` in Insights to `http://hub-api:8080/insights/reports`, and add `insights-web` to the hub's Docker network in the Insights `docker-compose.yml` (keep the networks it already has):

   ```yaml
   services:
     insights-web:
       networks:
         - intellifer
   networks:
     intellifer:
       external: true
   ```

The hub answers `200` once a report is stored, `409` for one it already has (same `id` and `resend`), `401` for a wrong signature or a timestamp more than 5 minutes off, and `503` when `INSIGHTS_SECRET` is empty. If Odoo cannot be reached after several tries, the report goes out by email only. PDFs are deleted from the hub after 7 days.

To try it on yourself first, set `INSIGHTS_ONLY_TO=you@example.com` (comma-separated for several). Reports for anyone else are accepted but **not sent**, and Insights still shows them as sent.

See what happened to recent reports:

```bash
docker compose -p intellifer exec hub-db psql -U intellifer -d intellifer_hub -c \
  "select r.received_at, r.kind, r.recipient_email, r.state, m.channel, m.state as sent, left(coalesce(m.error, r.note),80) as note
   from insight_reports r left join outbound_messages m on m.insight_report_id = r.id order by r.received_at desc limit 20;"
```

## Settings

All in `.env` (documented in `.env.example`). The ones most likely to change:

| Setting | Default | Meaning |
| --- | --- | --- |
| `PLANE_INTAKE_KEYWORDS` | bug, error, not working, crash, failed, fix, … | Words that make a burst of messages a bug report. |
| `PLANE_WHATSAPP_QUIET_SECONDS` | 120 | Wait this long after the last WhatsApp message before judging the burst. |
| `PLANE_EMAIL_QUIET_SECONDS` | 0 | Same for email. |
| `PLANE_NEW_TICKET_AFTER_IDLE_HOURS` | 24 | An open ticket idle this long gets a new ticket for the next report. |
| `PLANE_ACKNOWLEDGE_INTAKE` | true | Reply with the ticket number. |
| `PLANE_STATUS_REPLIES` | true | Reply when the ticket changes status (checked every `PLANE_STATUS_POLL_MINUTES`). |
| `PLANE_ATTACHMENT_MAX_MB` | 5 | Largest image copied to Plane (Plane's own limit defaults to 5 MB). |
| `REPLY_SIGNATURE` | Intellifer Support | Signs the replies. |
| `PLANE_NOTIFY_TEAM` | true | Tell the employees on the client project about each new intake item. Employees are the ones assigned to the project in Odoo. |
| `APP_ERROR_BATCH_SECONDS` | 60 | After an app's first error for a project, wait this long for more; they become one ticket. |
| `PLANE_TEAM_CHANNELS` | whatsapp | How employees are told: `whatsapp` (email when they have no phone), `email`, or `both`. |

After changing `.env`, run `./deploy.sh` again.

## Operating it

```bash
docker compose -p intellifer ps                          # what is running
docker compose -p intellifer logs -f hub-worker          # Gmail, Plane, replies, images
docker compose -p intellifer logs -f hub-api             # webhooks, API
docker compose -p intellifer down                        # stop (data is kept)
```

Never run `docker compose down -v`: it deletes the database and the saved WhatsApp login.

Back up the database:

```bash
docker compose -p intellifer exec -T hub-db pg_dump -U intellifer intellifer_hub > hub-$(date +%F).sql
```

Look at what happened to recent messages (Skipped rows say why):

```bash
docker compose -p intellifer exec hub-db psql -U intellifer -d intellifer_hub -c \
  "select c.channel, m.sender_normalized, left(m.body,40), m.plane_state, left(m.plane_error,80), c.plane_sequence_id
   from messages m join conversations c on c.id = m.conversation_id order by m.ingested_at desc limit 10;"
```

Queues that retry on their own and keep a reason when they give up: `messages.plane_state` (to Plane), `outbound_messages` (replies), `message_attachments` (images).

## Routes

| Route | Auth |
| --- | --- |
| `POST /webhooks/openwa` | `X-Webhook-Secret` |
| `GET /health/live`, `/health/ready`, `/health/openwa` | none |
| `GET /api/channels/health` | `X-Api-Key` |
| `GET /api/conversations`, `/api/conversations/{id}/messages` | `X-Api-Key` |
| `GET /api/customers/lookup?channel=&sender=` | `X-Api-Key` |
| `GET /api/plane/check` | `X-Api-Key` |
| `GET /api/team?project=` | `X-Api-Key` |
| `GET /api/emails/encrypted?take=&failed=` | `X-Api-Key` |
| `POST /insights/reports` | signature (`INSIGHTS_SECRET`) |
| `POST /api/errors` | none, or `X-App-Key` when `APP_ERROR_KEY` is set |

## Development

.NET 10 SDK. `dotnet test Intellifer.Hub.slnx` runs the unit tests. The WhatsApp adapter is `src/Intellifer.Hub.Infrastructure/OpenWa/OpenWaGateway.cs` (REST calls) and `src/Intellifer.Hub.Application/OpenWaEventInterpreter.cs` (webhook payloads).
