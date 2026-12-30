#!/usr/bin/env Rscript
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

library(testthat)

test_directory <- dirname(sub("^--file=", "", grep("^--file=", commandArgs(FALSE), value = TRUE)[[1L]]))
source(file.path(test_directory, "run_sf_lane.R"))

CONFIGURED_KEY <- "rotated-admin-key"
PREVIOUS_HEADERS <- "X-Previous: kept"

headers_seen_by_layer_listing <- function(previous_headers, list_layers = function() list(name = "target")) {
  withr::local_envvar(HONUA_ADMIN_API_KEY = CONFIGURED_KEY, GDAL_HTTP_HEADERS = previous_headers)
  seen <- NULL
  local_mocked_bindings(
    st_layers = function(...) {
      seen <<- Sys.getenv("GDAL_HTTP_HEADERS")
      list_layers()
    },
    .package = "sf"
  )
  verdict <- try(ext_aut_03(list(dsn = "stub", driver = "stub", layer = "target")), silent = TRUE)
  list(during = seen, after = Sys.getenv("GDAL_HTTP_HEADERS", NA_character_), verdict = verdict)
}

test_that("layer listing sends the configured admin key", {
  headers <- headers_seen_by_layer_listing(PREVIOUS_HEADERS)
  expect_equal(headers$during, paste0(ADMIN_API_KEY_HEADER, ": ", CONFIGURED_KEY))
  expect_false(inherits(headers$verdict, "try-error"))
})

test_that("previous GDAL headers are restored after the listing", {
  expect_equal(headers_seen_by_layer_listing(PREVIOUS_HEADERS)$after, PREVIOUS_HEADERS)
  expect_true(is.na(headers_seen_by_layer_listing(NA)$after))
})

test_that("previous GDAL headers are restored when the listing fails", {
  headers <- headers_seen_by_layer_listing(PREVIOUS_HEADERS, function() stop("listing failed"))
  expect_s3_class(headers$verdict, "try-error")
  expect_equal(headers$after, PREVIOUS_HEADERS)
})
