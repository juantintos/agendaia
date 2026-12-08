#!/usr/bin/env bash
# Simula un mensaje entrante de WhatsApp firmado como lo haría Meta.
# Uso: scripts/simular_mensaje.sh "Hola, quiero un corte mañana" [telefono]
set -euo pipefail
cd "$(dirname "$0")/.."
[ -f .env ] && set -a && . ./.env && set +a

TEXTO="${1:?Uso: $0 \"texto\" [telefono]}"
TEL="${2:-5213312345678}"
PNID="${PHONE_NUMBER_ID:-REEMPLAZAR_PHONE_NUMBER_ID}"   # el del seed demo
SECRET="${WHATSAPP_APP_SECRET:-dev-secret}"
URL="${API_URL:-http://localhost:8080}/webhooks/whatsapp"

BODY=$(python3 -c '
import json, sys, time, uuid
texto, tel, pnid = sys.argv[1:4]
print(json.dumps({"object": "whatsapp_business_account", "entry": [{"id": "0", "changes": [{"field": "messages", "value": {
  "messaging_product": "whatsapp",
  "metadata": {"display_phone_number": "0", "phone_number_id": pnid},
  "contacts": [{"profile": {"name": "Cliente Prueba"}, "wa_id": tel}],
  "messages": [{"from": tel, "id": "wamid.SIM" + uuid.uuid4().hex, "timestamp": str(int(time.time())),
                "type": "text", "text": {"body": texto}}]}}]}]}, ensure_ascii=False, separators=(",", ":")))
' "$TEXTO" "$TEL" "$PNID")

SIG=$(printf '%s' "$BODY" | openssl dgst -sha256 -hmac "$SECRET" -hex | sed 's/^.* //')

curl -sS -o /dev/null -w "HTTP %{http_code}\n" -X POST "$URL" \
  -H "Content-Type: application/json" -H "X-Hub-Signature-256: sha256=$SIG" --data-binary "$BODY"
echo "La respuesta aparece en unos segundos en: docker compose logs -f api"
