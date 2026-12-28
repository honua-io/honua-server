package io.honua.compat.frost;

import de.fraunhofer.iosb.ilt.sta.NotFoundException;
import de.fraunhofer.iosb.ilt.sta.ServiceFailureException;
import de.fraunhofer.iosb.ilt.sta.model.Datastream;
import de.fraunhofer.iosb.ilt.sta.model.EntityType;
import de.fraunhofer.iosb.ilt.sta.model.Observation;
import de.fraunhofer.iosb.ilt.sta.model.ObservedProperty;
import de.fraunhofer.iosb.ilt.sta.model.Sensor;
import de.fraunhofer.iosb.ilt.sta.model.Thing;
import de.fraunhofer.iosb.ilt.sta.model.ext.EntityList;
import de.fraunhofer.iosb.ilt.sta.model.ext.UnitOfMeasurement;
import de.fraunhofer.iosb.ilt.sta.service.SensorThingsService;
import java.io.IOException;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.time.Instant;
import java.time.ZoneOffset;
import java.time.ZonedDateTime;
import java.time.format.DateTimeFormatter;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.Iterator;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import org.apache.http.Header;
import org.apache.http.message.BasicHeader;
import org.json.JSONArray;
import org.json.JSONObject;

public final class FrostClientCompatRunner {
    private static final String CLIENT_LANE = "java-frost";
    private static final String CLIENT_VERSION = "FROST-Client=0.46";
    private static final String PROTOCOL = "sensorthings";
    private static final int SEED_OBSERVATION_COUNT = 5;
    private static final int PAGE_SIZE = 2;
    private static final int EXPECTED_TEMPORAL_WINDOW_COUNT = 3;
    private static final long MISSING_THING_ID = 999_999_999L;

    private static final List<String> COMMON_CORE_IDS = List.of(
        "CERT-CONN-01", "CERT-CONN-02", "CERT-AUTH-01", "CERT-AUTH-02",
        "CERT-DISC-01", "CERT-DISC-02", "CERT-SCHM-01", "CERT-SCHM-02",
        "CERT-QFLT-01", "CERT-QFLT-02", "CERT-PAGE-01", "CERT-PAGE-02",
        "CERT-GEOM-01", "CERT-GEOM-02", "CERT-ERRH-01", "CERT-ERRH-02",
        "CERT-RNDR-01", "CERT-RNDR-02"
    );

    private static final Set<String> APPLICABLE_IDS = Set.of(
        "CERT-CONN-01", "CERT-DISC-01", "CERT-DISC-02", "CERT-SCHM-01",
        "CERT-QFLT-01", "CERT-QFLT-02", "CERT-PAGE-01", "CERT-PAGE-02",
        "CERT-ERRH-01"
    );

    private static final class SeedEntities {
        Thing thing;
        Sensor sensor;
        ObservedProperty property;
        Datastream datastream;
        final List<Observation> observations = new ArrayList<>();
    }

    private static final class CaseRecord {
        final String status;
        final long durationMs;
        final Integer measuredCount;
        final String notes;

        private CaseRecord(String status, long durationMs, Integer measuredCount) {
            this.status = status;
            this.durationMs = durationMs;
            this.measuredCount = measuredCount;
            this.notes = "";
        }

        private CaseRecord(String status, long durationMs, String notes) {
            this.status = status;
            this.durationMs = durationMs;
            this.measuredCount = null;
            this.notes = notes;
        }

        static CaseRecord pass(long durationMs, int measuredCount) {
            return new CaseRecord("pass", durationMs, Integer.valueOf(measuredCount));
        }

        static CaseRecord fail(long durationMs, String notes) {
            return new CaseRecord("fail", durationMs, notes);
        }
    }

    public static void main(String[] args) throws Exception {
        String baseUrl = envOrDefault("HONUA_BASE_URL", "http://honua:5000").replaceAll("/+$", "");
        String apiKey = envOrDefault("HONUA_ADMIN_API_KEY", "");
        Path outputDir = Path.of(envOrDefault("HONUA_FROST_OUTPUT_DIR", "/output"));
        SensorThingsService service = createService(baseUrl + "/sta/v1.1/", apiKey);
        Map<String, CaseRecord> recorded = new LinkedHashMap<>();
        SeedEntities seed = new SeedEntities();
        try {
            runSuite(service, seed, recorded);
        } finally {
            cleanupSeed(service, seed);
        }
        writeEnvelope(outputDir, recorded);
        boolean anyFailed = recorded.values().stream().anyMatch(r -> "fail".equals(r.status));
        System.exit(anyFailed ? 1 : 0);
    }

    private static SensorThingsService createService(String staUrl, String apiKey) throws Exception {
        SensorThingsService service = new SensorThingsService(URI.create(staUrl).toURL());
        if (!apiKey.isEmpty()) {
            List<Header> headers = List.of(new BasicHeader("X-API-Key", apiKey));
            service.getClientBuilder().setDefaultHeaders(headers);
            service.rebuildHttpClient();
        }
        return service;
    }

    private static void runSuite(
        SensorThingsService service,
        SeedEntities seed,
        Map<String, CaseRecord> recorded
    ) {
        recordCase(recorded, "CERT-CONN-01", () -> verifyConnection(service));
        recordCase(recorded, "CERT-DISC-01", () -> verifyDiscovery(service));
        recordCase(recorded, "CERT-SCHM-01", () -> seedGraph(service, seed));
        recordCase(recorded, "CERT-DISC-02", () -> verifyMetadataAndNavigation(service, seed));
        recordCase(recorded, "CERT-PAGE-01", () -> verifyTopSkipPagination(seed));
        recordCase(recorded, "CERT-PAGE-02", () -> verifyFullIteratorPagination(seed));
        recordCase(recorded, "CERT-QFLT-01", () -> verifyTemporalFilter(seed));
        recordCase(recorded, "CERT-QFLT-02", () -> verifyTemporalOrder(seed));
        recordCase(recorded, "CERT-ERRH-01", () -> verifyNotFoundError(service));
    }

    private static int verifyConnection(SensorThingsService service) throws ServiceFailureException {
        EntityList<Thing> things = service.things().query().top(1).list();
        return things.size();
    }

    private static int verifyDiscovery(SensorThingsService service) throws ServiceFailureException {
        service.things().query().top(1).list();
        service.sensors().query().top(1).list();
        service.observedProperties().query().top(1).list();
        service.datastreams().query().top(1).list();
        service.observations().query().top(1).list();
        return EntityType.values().length;
    }

    private static int seedGraph(SensorThingsService service, SeedEntities seed) throws ServiceFailureException {
        String suffix = String.valueOf(Instant.now().toEpochMilli());
        seed.thing = new Thing("FROST Compat Thing " + suffix, "Deterministic SensorThings client lane thing");
        service.create(seed.thing);
        seed.sensor = new Sensor("FROST Sensor " + suffix, "Temperature sensor", "text/plain", "calibration-v1");
        service.create(seed.sensor);
        seed.property = new ObservedProperty(
            "Temperature " + suffix,
            "http://www.qudt.org/qudt/owl/1.0.0/quantity/Instances.html/Temperature",
            "Ambient air temperature"
        );
        service.create(seed.property);
        UnitOfMeasurement uom = new UnitOfMeasurement(
            "degree Celsius", "degC", "http://www.qudt.org/qudt/owl/1.0.0/unit/Instances.html/DegreeCelsius"
        );
        seed.datastream = new Datastream(
            "FROST Datastream " + suffix,
            "Temporal observation series",
            "http://www.opengis.net/def/observationType/OGC-OM/2.0/OM_Measurement",
            uom
        );
        seed.datastream.setThing(seed.thing);
        seed.datastream.setSensor(seed.sensor);
        seed.datastream.setObservedProperty(seed.property);
        service.create(seed.datastream);
        for (int idx = 0; idx < SEED_OBSERVATION_COUNT; idx++) {
            ZonedDateTime ts = ZonedDateTime.of(2026, 1, 1 + idx, 0, 0, 0, 0, ZoneOffset.UTC);
            Observation obs = new Observation(20.0 + idx, ts);
            obs.setResultTime(ts);
            obs.setDatastream(seed.datastream);
            service.create(obs);
            seed.observations.add(obs);
        }
        return seed.observations.size();
    }

    private static int verifyMetadataAndNavigation(
        SensorThingsService service,
        SeedEntities seed
    ) throws ServiceFailureException {
        Thing loadedThing = service.things().find(seed.thing.getId());
        if (loadedThing == null || !seed.thing.getName().equals(loadedThing.getName())) {
            throw new IllegalStateException("Created Thing readback mismatch");
        }
        EntityList<Datastream> streams = loadedThing.datastreams().query().list();
        if (streams.size() != 1) {
            throw new IllegalStateException("Expected 1 linked Datastream, got " + streams.size());
        }
        return streams.size();
    }

    private static int verifyTopSkipPagination(SeedEntities seed) throws ServiceFailureException {
        EntityList<Observation> firstPage = seed.datastream.observations()
            .query().orderBy("phenomenonTime asc").top(PAGE_SIZE).skip(0).count().list();
        EntityList<Observation> secondPage = seed.datastream.observations()
            .query().orderBy("phenomenonTime asc").top(PAGE_SIZE).skip(PAGE_SIZE).list();
        if (firstPage.size() != PAGE_SIZE || secondPage.size() != PAGE_SIZE) {
            throw new IllegalStateException("Unexpected page sizes: " + firstPage.size() + ", " + secondPage.size());
        }
        if (firstPage.getCount() != SEED_OBSERVATION_COUNT) {
            throw new IllegalStateException("Expected @iot.count=5, got " + firstPage.getCount());
        }
        if (firstPage.toList().get(0).getId().equals(secondPage.toList().get(0).getId())) {
            throw new IllegalStateException("Pagination pages overlapped on first observation id");
        }
        return firstPage.size() + secondPage.size();
    }

    private static int verifyFullIteratorPagination(SeedEntities seed) throws ServiceFailureException {
        EntityList<Observation> paged = seed.datastream.observations()
            .query().orderBy("phenomenonTime asc").top(PAGE_SIZE).list();
        Set<Object> seenIds = new HashSet<>();
        Iterator<Observation> iter = paged.fullIterator();
        while (iter.hasNext()) {
            Observation obs = iter.next();
            if (!seenIds.add(obs.getId())) {
                throw new IllegalStateException("Duplicate observation across @iot.nextLink: " + obs.getId());
            }
        }
        if (seenIds.size() != SEED_OBSERVATION_COUNT) {
            throw new IllegalStateException("Expected 5 observations across fullIterator, got " + seenIds.size());
        }
        return seenIds.size();
    }

    private static int verifyTemporalFilter(SeedEntities seed) throws ServiceFailureException {
        String filter = "phenomenonTime ge 2026-01-02T00:00:00Z and phenomenonTime le 2026-01-04T00:00:00Z";
        EntityList<Observation> window = seed.datastream.observations()
            .query().filter(filter).orderBy("phenomenonTime asc").list();
        if (window.size() != EXPECTED_TEMPORAL_WINDOW_COUNT) {
            throw new IllegalStateException("Expected 3 observations in temporal window, got " + window.size());
        }
        return window.size();
    }

    private static int verifyTemporalOrder(SeedEntities seed) throws ServiceFailureException {
        EntityList<Observation> ordered = seed.datastream.observations()
            .query().orderBy("phenomenonTime desc").top(1).list();
        if (ordered.size() != 1) {
            throw new IllegalStateException("Expected 1 latest observation, got " + ordered.size());
        }
        Number val = (Number) ordered.toList().get(0).getResult();
        if (Math.abs(val.doubleValue() - 24.0) > 1e-6) {
            throw new IllegalStateException("Expected latest observation result 24.0, got " + val);
        }
        return ordered.size();
    }

    private static int verifyNotFoundError(SensorThingsService service) {
        try {
            service.things().find(MISSING_THING_ID);
            throw new IllegalStateException("Expected 404 for nonexistent Thing id");
        } catch (NotFoundException expected) {
            return 404;
        } catch (ServiceFailureException ex) {
            if (ex.getMessage() != null && ex.getMessage().contains("404")) {
                return 404;
            }
            throw new IllegalStateException("Unexpected error for missing Thing: " + ex.getMessage(), ex);
        }
    }

    private static void cleanupSeed(SensorThingsService service, SeedEntities seed) {
        for (Observation obs : seed.observations) {
            deleteQuietly(service, obs);
        }
        deleteQuietly(service, seed.datastream);
        deleteQuietly(service, seed.thing);
        deleteQuietly(service, seed.sensor);
        deleteQuietly(service, seed.property);
    }

    private static <T extends de.fraunhofer.iosb.ilt.sta.model.Entity<T>> void deleteQuietly(
        SensorThingsService service,
        T entity
    ) {
        if (entity == null || entity.getId() == null) {
            return;
        }
        try {
            service.delete(entity);
        } catch (ServiceFailureException ignored) {
            // Best-effort cleanup of fixture entities created by this run.
        }
    }

    @FunctionalInterface
    private interface CheckAction {
        int execute() throws Exception;
    }

    private static void recordCase(Map<String, CaseRecord> recorded, String caseId, CheckAction action) {
        long start = System.nanoTime();
        try {
            int count = action.execute();
            long elapsedMs = (System.nanoTime() - start) / 1_000_000L;
            recorded.put(caseId, CaseRecord.pass(elapsedMs, count));
        } catch (Exception ex) {
            long elapsedMs = (System.nanoTime() - start) / 1_000_000L;
            String msg = ex.getMessage() == null ? ex.getClass().getSimpleName() : ex.getMessage();
            recorded.put(caseId, CaseRecord.fail(elapsedMs, msg.substring(0, Math.min(msg.length(), 400))));
        }
    }

    private static JSONObject summarizeResults(JSONArray results) {
        int passed = 0;
        int failed = 0;
        int skipped = 0;
        int notApplicable = 0;
        for (int idx = 0; idx < results.length(); idx++) {
            String st = results.getJSONObject(idx).getString("status");
            if ("pass".equals(st)) {
                passed++;
            } else if ("fail".equals(st)) {
                failed++;
            } else if ("skip".equals(st)) {
                skipped++;
            } else {
                notApplicable++;
            }
        }
        return new JSONObject()
            .put("total", COMMON_CORE_IDS.size())
            .put("passed", passed)
            .put("failed", failed)
            .put("skipped", skipped)
            .put("not_applicable", notApplicable);
    }

    private static void writeEnvelope(Path outputDir, Map<String, CaseRecord> recorded) throws IOException {
        Files.createDirectories(outputDir);
        Instant now = Instant.now();
        String runId = envOrDefault(
            "CERT_RUN_ID",
            envOrDefault("GITHUB_RUN_ID", DateTimeFormatter.ofPattern("yyyyMMdd'T'HHmmss'Z'").withZone(ZoneOffset.UTC).format(now))
        );
        JSONArray results = new JSONArray();
        for (String id : COMMON_CORE_IDS) {
            results.put(buildResultRow(id, recorded.get(id)));
        }
        JSONObject envelope = new JSONObject();
        envelope.put("schema_version", "1.0");
        envelope.put("run_id", runId);
        envelope.put("run_date", now.toString());
        envelope.put("server_version", envOrDefault("HONUA_FROST_SERVER_COMMIT", "unknown"));
        envelope.put("client_lane", CLIENT_LANE);
        envelope.put("client_version", CLIENT_VERSION);
        envelope.put("protocol", PROTOCOL);
        envelope.put("environment", System.getenv("CI") != null ? "ci" : "local");
        envelope.put("results", results);
        envelope.put("summary", summarizeResults(results));
        envelope.put("cite_results", JSONObject.NULL);
        envelope.put("extensions", new JSONArray());
        Path outFile = outputDir.resolve(runId + "-" + CLIENT_LANE + "-" + PROTOCOL + ".cert.json");
        Files.writeString(outFile, envelope.toString(2) + "\n", StandardCharsets.UTF_8);
    }

    private static JSONObject buildResultRow(String id, CaseRecord record) {
        JSONObject row = new JSONObject();
        row.put("test_case_id", id);
        if (record != null) {
            row.put("status", record.status);
            row.put("duration_ms", record.durationMs);
            row.put("measured_count", record.measuredCount == null ? JSONObject.NULL : record.measuredCount);
            row.put("measured_delta", JSONObject.NULL);
            row.put("notes", record.notes);
            row.put("evidence_ref", "");
            return row;
        }
        boolean applicable = APPLICABLE_IDS.contains(id);
        row.put("status", applicable ? "skip" : "not-applicable");
        row.put("duration_ms", JSONObject.NULL);
        row.put("measured_count", JSONObject.NULL);
        row.put("measured_delta", JSONObject.NULL);
        row.put("notes", applicable ? "Case did not run." : "Not applicable to SensorThings FROST-Client lane.");
        row.put("evidence_ref", "");
        return row;
    }

    private static String envOrDefault(String name, String fallback) {
        String val = System.getenv(name);
        return (val == null || val.isBlank()) ? fallback : val;
    }
}
