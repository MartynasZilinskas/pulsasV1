# Local PostgreSQL image

Aspire builds this local image; cold builds need the base-image registry and
the pinned PGMQ source archive. The image does not run schema initialization or
automatic extension upgrades. DatabaseSetup applies migrations. Keep the existing
data volume when changing images.

Deployment uses the provider's image, not this Containerfile. Provisioning must
supply PostGIS and a compatible PGMQ version. Npgmq's grouped-head API requires
PGMQ >= **1.11.1**; the currently verified pair is Npgmq **1.13.0** / PGMQ
**1.13.1**. Provider compatibility and extension provisioning are not yet tested.

The [disposable Worker tests](../../../../tests/Pulsas.Worker.Tests/README.md)
qualify the local pair, not provider deployment or production throughput.
