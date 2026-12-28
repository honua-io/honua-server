FROM maven:3.9.11-eclipse-temurin-21@sha256:6fdc855a6ed81d288ca7ca37ac6ff5e9308b612485c0801d70b25a858c83d237 AS build

WORKDIR /src/frost-lane
COPY docker/client-compat/frost/pom.xml ./pom.xml
COPY docker/client-compat/frost/src ./src

RUN mvn --batch-mode --no-transfer-progress package \
    && cp target/frost-client-lane-1.0.0.jar /tmp/frost-client-lane.jar \
    && test -s /tmp/frost-client-lane.jar

FROM eclipse-temurin:21-jre@sha256:29a28010cbba870b62ada5c495c258393aef8476c9ba886059de4901024bbd6b

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl \
    && apt-get clean \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /workspace
COPY --from=build /tmp/frost-client-lane.jar /opt/frost/frost-client-lane.jar
COPY docker/client-compat/frost/run.sh /usr/local/bin/run-frost-lane
RUN chmod +x /usr/local/bin/run-frost-lane

ENTRYPOINT ["/usr/local/bin/run-frost-lane"]
