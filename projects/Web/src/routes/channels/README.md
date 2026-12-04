# Channels evidence

Channel history orders by server arrival, not the sender's clock. Neither
claimed sender names nor path prefixes verify a node identity. Scope on a
timeline message describes its representative packet; inspect the exact packet
for per-variant scope. Direct reception totals are not packet-variant or distinct
observer totals. History does not replay missed live events or delete orphaned
messages without retained evidence.

The fixture story and intercepted browser tests do not establish live
integration. Use the [disposable Worker test setup](../../../../../tests/Pulsas.Worker.Tests/README.md)
for the opt-in browser → Vite → Gateway → PostgreSQL smoke case. The Vite proxy
uses the local Gateway origin supplied by Aspire (or `PULSAS_GATEWAY_URL`); it is
not production routing. Running Vite directly does not start a backend.
