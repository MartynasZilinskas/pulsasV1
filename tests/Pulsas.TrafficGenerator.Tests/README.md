# Traffic generator tests

Normal `dotnet test` runs payload/configuration and local stalled-connection tests.
Broker tests are skipped unless explicitly enabled: they publish synthetic data to
the local broker and control the generator on ports 9001 and 5300. Do not run
them against a stack in use.

For a local development stack approved for synthetic traffic, start Aspire with
these settings. This uses the normal development volumes, not a disposable database.

```sh
TrafficGenerator__Scenario=Kaunas TrafficGenerator__Rounds=7 aspire run
```

Then, in another terminal:

```sh
PULSAS_LOCAL_MQTT_TESTS=1 dotnet test tests/Pulsas.TrafficGenerator.Tests --no-restore
```

The test uses the Kaunas fixture with 3 observers, VNO, and QoS 1, checks real subscriber
delivery, five ADVERT signers, scoped chat interleaved after their introductions, and
concurrent start/stop and restart.
Stop Aspire with Ctrl+C afterward; preserve existing volumes. MQTT delivery is
not evidence of Worker ingestion or database persistence.

The scoped chat fixture uses the [companion radio's transport code](https://github.com/meshcore-dev/MeshCore/blob/a2921870ce519bc05db29e1a8aa6d717ba19624c/src/helpers/TransportKeyStore.cpp#L4-L17).
Use `KaunasChatTests` to check the wire bytes and synthetic schedule without a
broker. Publication order does not prove that the Worker committed node evidence.
