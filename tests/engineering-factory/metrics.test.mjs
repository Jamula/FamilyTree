import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  HOURLY_INTERVAL_MS,
  TARGET_EVENT_RESPONSE_MS,
  UNKNOWN,
  benchmarkShadowVsHourly,
  computeDeliveryMetrics,
  computeHourlyPollWaitMs
} from '../../tools/engineering-factory/metrics.mjs';

test('computeDeliveryMetrics computes verified distributions and reports unknown when data is absent', () => {
  const empty = computeDeliveryMetrics([]);
  assert.equal(empty.eligibleToMergeMs.median, UNKNOWN);
  assert.equal(empty.dispatchIdleMs.median, UNKNOWN);
  assert.equal(empty.timeToGreenMs.median, UNKNOWN);
  assert.equal(empty.reviewRounds.median, UNKNOWN);
  assert.equal(empty.acceptedThroughputPerDay, UNKNOWN);
  assert.equal(empty.costPerVerifiedUnit, UNKNOWN);
  assert.equal(empty.mutationsExecuted, 0);

  const nonArray = computeDeliveryMetrics(null);
  assert.equal(nonArray.acceptedThroughputPerDay, UNKNOWN);

  const measured = computeDeliveryMetrics(
    [
      {
        eligibleAtMs: 10_000,
        mergedAtMs: 40_000,
        readyAtMs: 1_000,
        dispatchedAtMs: 5_000,
        prOpenedAtMs: 5_000,
        checksGreenAtMs: 65_000,
        reviewRounds: 1,
        accepted: true,
        verified: true,
        creditsUsed: 4,
        duplicateDispatch: false,
        gateBypassed: false,
        mutationsExecuted: 0
      },
      {
        eligibleAtMs: 20_000,
        mergedAtMs: 80_000,
        readyAtMs: 2_000,
        dispatchedAtMs: 12_000,
        prOpenedAtMs: 12_000,
        checksGreenAtMs: 132_000,
        reviewRounds: 2,
        accepted: true,
        verified: true,
        creditsUsed: 6,
        duplicateDispatch: true,
        gateBypassed: true,
        mutationsExecuted: 1
      },
      null
    ],
    { windowDays: 2 }
  );

  assert.equal(measured.eligibleToMergeMs.count, 2);
  assert.equal(measured.eligibleToMergeMs.median, 45_000);
  assert.equal(measured.dispatchIdleMs.median, 7_000);
  assert.equal(measured.timeToGreenMs.mean, 90_000);
  assert.equal(measured.reviewRounds.max, 2);
  assert.equal(measured.acceptedThroughputPerDay, 1);
  assert.equal(measured.costPerVerifiedUnit, 5);
  assert.equal(measured.duplicateDispatches, 1);
  assert.equal(measured.gateBypasses, 1);
  assert.equal(measured.mutationsExecuted, 1);

  // Missing credits on any verified unit makes costPerVerifiedUnit 'unknown'
  const partialCredits = computeDeliveryMetrics(
    [
      { accepted: true, verified: true, creditsUsed: 5 },
      { accepted: true, verified: true, creditsUsed: null }
    ],
    { windowDays: 1 }
  );
  assert.equal(partialCredits.costPerVerifiedUnit, UNKNOWN);
  assert.equal(partialCredits.acceptedThroughputPerDay, 2);
});

test('computeHourlyPollWaitMs and benchmarkShadowVsHourly evaluate <2 min target honestly', () => {
  assert.equal(computeHourlyPollWaitMs(0, HOURLY_INTERVAL_MS), 0);
  assert.equal(computeHourlyPollWaitMs(600_000, HOURLY_INTERVAL_MS), 3_000_000);
  assert.equal(computeHourlyPollWaitMs(Number.NaN, HOURLY_INTERVAL_MS), null);

  const emptyBench = benchmarkShadowVsHourly([]);
  assert.equal(emptyBench.sampleCount, 0);
  assert.equal(emptyBench.meetsUnderTwoMinTarget, UNKNOWN);
  assert.equal(emptyBench.medianSpeedupFactor, UNKNOWN);
  assert.equal(emptyBench.tenXHypothesisStatus, 'hypothesis_not_production_claim');

  const fastBench = benchmarkShadowVsHourly([
    { occurredAtMs: 600_000, decidedAtMs: 605_000, hourlyProcessingMs: 2_000 },
    { occurredAtMs: 1_800_000, decidedAtMs: 1_804_000 },
    { occurredAtMs: 2_400_000, decidedAtMs: 2_406_000 },
    null
  ]);
  assert.equal(fastBench.sampleCount, 3);
  assert.equal(fastBench.targetResponseMs, TARGET_EVENT_RESPONSE_MS);
  assert.equal(fastBench.meetsUnderTwoMinTarget, true);
  assert.equal(fastBench.shadowResponseMs.median, 5_000);
  assert.equal(fastBench.hourlyBaselineMs.median, 1_800_000);
  assert.equal(fastBench.medianSpeedupFactor, 360);

  const slowBench = benchmarkShadowVsHourly([{ occurredAtMs: 0, decidedAtMs: 180_000 }], {
    pollIntervalMs: 3_600_000,
    targetResponseMs: 120_000
  });
  assert.equal(slowBench.meetsUnderTwoMinTarget, false);
});
