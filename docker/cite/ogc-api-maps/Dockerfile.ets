FROM maven:3.9.11-eclipse-temurin-17@sha256:e4a7ace3dc0d645ed97f8d9ad0b0d3f0b14fa8d150138f27f116d7105a639b82 AS build

ARG ETS_COMMIT=83d256077c8dc620c0945d84f44306cd6b7783a2

RUN git clone --filter=blob:none https://github.com/opengeospatial/ets-ogcapi-maps10.git /src/ets \
    && cd /src/ets \
    && git checkout --detach "${ETS_COMMIT}" \
    && test "$(git rev-parse HEAD)" = "${ETS_COMMIT}" \
    && mvn --batch-mode --no-transfer-progress -DskipTests package \
    && cp "$(find target -maxdepth 1 -type f -name '*-aio.jar' -print -quit)" /tmp/ets-aio.jar \
    && test -s /tmp/ets-aio.jar

FROM eclipse-temurin:17-jre@sha256:13cc28a6cc72a38ce1f00c906be3580c1a3e604b8984d694f369a96742abc93b

ARG ETS_COMMIT=83d256077c8dc620c0945d84f44306cd6b7783a2

RUN useradd --create-home --uid 10001 --shell /usr/sbin/nologin cite
COPY --from=build /tmp/ets-aio.jar /opt/ets/ets-ogcapi-maps10-aio.jar
RUN printf 'suite=ets-ogcapi-maps10\nversion=1.10-SNAPSHOT\ncommit=%s\nsource=https://github.com/opengeospatial/ets-ogcapi-maps10\npackaging=upstream-aio\n' \
        "${ETS_COMMIT}" > /opt/ets/PROVENANCE \
    && chown -R cite:cite /opt/ets

USER cite
WORKDIR /home/cite
ENTRYPOINT ["java", "-jar", "/opt/ets/ets-ogcapi-maps10-aio.jar"]
