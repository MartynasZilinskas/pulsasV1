# Traffic generator tests

Normal `dotnet test` runs payload/configuration and local stalled-connection tests.
Broker tests are skipped unless explicitly enabled: they publish synthetic data to
the local broker and control the generator on ports 9001 and 5300. Do not run
them against a stack in use.

For a local development stack approved for synthetic traffic, start Aspire with
these settings. This uses the normal development volumes, not a disposable database.

```sh
TrafficGenerator__Rounds=7 aspire run
```

Then, in another terminal:

```sh
PULSAS_LOCAL_MQTT_TESTS=1 dotnet test tests/Pulsas.TrafficGenerator.Tests --no-restore
```

The test uses 3 observers, VNO, and QoS 1 (the defaults), checks real subscriber
delivery, five ADVERT signers, scoped chat interleaved after their introductions, and
concurrent start/stop and restart.
Stop Aspire with Ctrl+C afterward; preserve existing volumes. MQTT delivery is
not evidence of Worker ingestion or database persistence.

## Scoped chat fixture

The normal generator run sends to public `#test` with MeshCore transport scope
`#lt`, independently of the configured MQTT
broker and region. The [companion radio's transport code](https://github.com/meshcore-dev/MeshCore/blob/a2921870ce519bc05db29e1a8aa6d717ba19624c/src/helpers/TransportKeyStore.cpp#L4-L17)
is carried by `TransportFlood`; no production defaults change.

One repeater advertises every five seconds by default, starting immediately.
Each ADVERT produces five separately paced reports. Chat starts after each
repeater has advertised once. This publication order does not imply the Worker has
committed any node evidence. Five clients take turns in one stream. Each send
produces two separately paced reports with the same encoded payload and different
forwarding paths. The 1–2 second jitter is between logical sends on the schedule;
broker backpressure can delay delivery. Settings that cannot fit the introduction
and five turns fail the run rather than falling back to ADVERT-only traffic.

The fast, broker-free `KaunasChatTests` verify the bytes and schedule. The default
development AppHost adds `#test` and `#lt` to the Worker's catalogues if missing,
without replacing configured entries. The scope is encoded on the wire and
configured in the Worker, but is not yet resolved to a label in the browser.
An isolated-stack check of one canonical row and both receptions still needs
to exercise the Worker, Gateway, and browser.
