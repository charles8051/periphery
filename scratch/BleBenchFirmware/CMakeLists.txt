# Copyright 2026 Charles Lee
# SPDX-License-Identifier: AGPL-3.0-only

cmake_minimum_required(VERSION 3.20.0)
find_package(Zephyr REQUIRED HINTS $ENV{ZEPHYR_BASE})
project(ble_bench_peripheral)

target_sources(app PRIVATE src/main.c)
