# Dockerized Unbounded Integration Test Services

The tests in the [unbounded integration tests solution](../UnboundedIntegrationTests.sln) depend on external resources to function properly, e.g. tests for MySql database instrumentation need to connect to a MySql database.  The assets in this path allow a developer to use Docker Desktop to run the necessary services for the tests.

## Requirements

* Windows 10 
* [Docker Desktop 2.2+](https://docs.docker.com/docker-for-windows/install/)

Note: while not a hard requirement, the containers will perform better if you use [Docker Desktop's WSL2 (Windows Subsystem for Linux 2) backend](https://docs.docker.com/docker-for-windows/wsl/), so having WSL2 enabled on your Windows 10 system is a good idea.

## Running the containers

**Notes**:

* This folder has Dockerfiles that set up Linux containerized services and can be used with Docker Desktop's WSL2 backend. Developers should use these containers in their system to run unbounded integration tests.

* All commands below should be run from a shell (we've tested Powershell and "git-bash") in the same location as this README.
* Before Docker containers can be used the first time, they need to be built by executing `docker compose build`.

### All

To run all services:

`docker compose up`

If you don't want to follow the output of the services, you can run them in the background (detached) like this:

`docker compose up -d`

To stop the services:

`docker compose down`

**Note**: launching all of the services takes a lot of time (as much as 15 minutes in our testing) and a lot of system resources.  Unless you need to run all of the unbounded integration tests (e.g. if you've made a change to a core part of the test framework as opposed to an individual test or piece of instrumentation) it is not recommended to do this.

### Individually

It is generally best to only the the service for the tests you happen to be working on at the time (see note above).  To run a single service, execute the following:

`docker compose up <service>`

See the docker-compose.yml file for the names of the services provided.

### IBM MQ queue manager entity (optional)

The `ibmmq-entity` profile adds an IBM MQ metrics exporter and an OpenTelemetry collector. They send queue manager metrics to New Relic, which creates an `IBMMQ_MANAGER` entity with a `qmid` tag. Use this profile to test APM-to-IBM MQ entity relationships. The integration tests do not need it, and it does not start with `docker compose up`.

`NEW_RELIC_LICENSE_KEY` must be set to a staging license key. The collector sends to staging by default; set `NEW_RELIC_OTLP_ENDPOINT` to change this. A production key fails against the staging endpoint, and only the collector log shows the error.

The entity is identified by the queue manager name and `host.id`, which the collector takes from the `COMPUTERNAME` environment variable. Linux and macOS do not set this variable, so every such machine sends `ibmmq-local`, and developers who share a New Relic account share one entity. Set `COMPUTERNAME` before you start the profile to avoid this.

`docker compose up -d ibmmq-collector`

This starts the queue manager, the exporter, and the collector, and no other service. The exporter is built from source the first time.

Stop them with `docker compose stop ibmmq-exporter ibmmq-collector`. A plain `docker compose down` leaves the exporter and the collector running.

## Configuring user secrets

The integration tests, including the unbounded ones, use `dotnet user-secrets` to manage confuration data, including the connection strings needed to access these external services.  An [example-secrets.json](example-secrets.json) file has been provided which contains connection strings for all of the containerized unbounded services.  See the [integration test documentation](../../../../docs/integration-tests.md) for how to install the user secrets.
