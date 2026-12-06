// Honest metrics and shadow-vs-hourly benchmark calculations.
// Reports 'unknown' whenever verified source measurements are absent;
// never fabricates gains or treats the 10x hypothesis as proven.

export const UNKNOWN = 'unknown';
export const TARGET_EVENT_RESPONSE_MS = 120_000; // < 2 minutes
export const HOURLY_INTERVAL_MS = 3_600_000; // 60 minutes

function finiteNonNegative(values) {
  return values.filter(value => Number.isFinite(value) && value >= 0).sort((a, b) => a - b);
}

function summarize(values) {
  const clean = finiteNonNegative(values);
  if (clean.length === 0) {
    return Object.freeze({ count: 0, min: UNKNOWN, median: UNKNOWN, p95: UNKNOWN, max: UNKNOWN, mean: UNKNOWN });
  }
  const mid = Math.floor(clean.length / 2);
  const median = clean.length % 2 === 1 ? clean[mid] : (clean[mid - 1] + clean[mid]) / 2;
  const p95Index = Math.min(clean.length - 1, Math.ceil(clean.length * 0.95) - 1);
  const mean = clean.reduce((acc, value) => acc + value, 0) / clean.length;
  return Object.freeze({
    count: clean.length,
    min: clean[0],
    median,
    p95: clean[p95Index],
    max: clean[clean.length - 1],
    mean: Math.round(mean * 100) / 100
  });
}

function durationIfValid(startMs, endMs) {
  if (!Number.isFinite(startMs) || !Number.isFinite(endMs) || endMs < startMs) {
    return null;
  }
  return endMs - startMs;
}

export function computeDeliveryMetrics(records = [], options = {}) {
  if (!Array.isArray(records)) {
    return Object.freeze({
      eligibleToMergeMs: summarize([]),
      dispatchIdleMs: summarize([]),
      timeToGreenMs: summarize([]),
      reviewRounds: summarize([]),
      acceptedThroughputPerDay: UNKNOWN,
      costPerVerifiedUnit: UNKNOWN,
      verifiedAcceptedCount: 0,
      duplicateDispatches: 0,
      gateBypasses: 0,
      mutationsExecuted: 0
    });
  }

  const eligibleToMerge = [];
  const dispatchIdle = [];
  const timeToGreen = [];
  const reviewRounds = [];
  let verifiedAcceptedCount = 0;
  let duplicateDispatches = 0;
  let gateBypasses = 0;
  let mutationsExecuted = 0;
  let totalCredits = 0;
  let allCreditsKnown = true;

  for (const record of records) {
    if (!record || typeof record !== 'object') continue;

    const e2m = durationIfValid(record.eligibleAtMs, record.mergedAtMs);
    if (e2m !== null) eligibleToMerge.push(e2m);

    const idle = durationIfValid(record.readyAtMs, record.dispatchedAtMs);
    if (idle !== null) dispatchIdle.push(idle);

    const ttg = durationIfValid(record.prOpenedAtMs, record.checksGreenAtMs);
    if (ttg !== null) timeToGreen.push(ttg);

    if (Number.isSafeInteger(record.reviewRounds) && record.reviewRounds >= 0) {
      reviewRounds.push(record.reviewRounds);
    }

    if (record.duplicateDispatch === true) duplicateDispatches += 1;
    if (record.gateBypassed === true) gateBypasses += 1;
    if (Number.isSafeInteger(record.mutationsExecuted) && record.mutationsExecuted > 0) {
      mutationsExecuted += record.mutationsExecuted;
    }

    if (record.accepted === true && record.verified === true) {
      verifiedAcceptedCount += 1;
      if (Number.isFinite(record.creditsUsed) && record.creditsUsed >= 0) {
        totalCredits += record.creditsUsed;
      } else {
        allCreditsKnown = false;
      }
    }
  }

  const windowDays = options.windowDays;
  const acceptedThroughputPerDay =
    Number.isFinite(windowDays) && windowDays > 0 && verifiedAcceptedCount > 0
      ? Math.round((verifiedAcceptedCount / windowDays) * 1000) / 1000
      : UNKNOWN;

  const costPerVerifiedUnit =
    verifiedAcceptedCount > 0 && allCreditsKnown
      ? Math.round((totalCredits / verifiedAcceptedCount) * 1000) / 1000
      : UNKNOWN;

  return Object.freeze({
    eligibleToMergeMs: summarize(eligibleToMerge),
    dispatchIdleMs: summarize(dispatchIdle),
    timeToGreenMs: summarize(timeToGreen),
    reviewRounds: summarize(reviewRounds),
    acceptedThroughputPerDay,
    costPerVerifiedUnit,
    verifiedAcceptedCount,
    duplicateDispatches,
    gateBypasses,
    mutationsExecuted
  });
}

// Compute wait time until the next hourly poll boundary at pollIntervalMs.
export function computeHourlyPollWaitMs(eventOccurredAtMs, pollIntervalMs = HOURLY_INTERVAL_MS, epochOffsetMs = 0) {
  if (!Number.isFinite(eventOccurredAtMs) || !Number.isFinite(pollIntervalMs) || pollIntervalMs <= 0) {
    return null;
  }
  const shifted = eventOccurredAtMs - epochOffsetMs;
  const remainder = ((shifted % pollIntervalMs) + pollIntervalMs) % pollIntervalMs;
  return remainder === 0 ? 0 : pollIntervalMs - remainder;
}

export function benchmarkShadowVsHourly(eventSamples = [], options = {}) {
  const pollIntervalMs =
    Number.isFinite(options.pollIntervalMs) && options.pollIntervalMs > 0
      ? options.pollIntervalMs
      : HOURLY_INTERVAL_MS;
  const targetMs =
    Number.isFinite(options.targetResponseMs) && options.targetResponseMs > 0
      ? options.targetResponseMs
      : TARGET_EVENT_RESPONSE_MS;

  const shadowLatencies = [];
  const hourlyLatencies = [];

  if (Array.isArray(eventSamples)) {
    for (const sample of eventSamples) {
      if (!sample || typeof sample !== 'object') continue;
      const shadowMs = durationIfValid(sample.occurredAtMs, sample.decidedAtMs);
      if (shadowMs !== null) {
        shadowLatencies.push(shadowMs);
      }
      const hourlyWait = computeHourlyPollWaitMs(sample.occurredAtMs, pollIntervalMs, options.epochOffsetMs ?? 0);
      if (hourlyWait !== null) {
        const processingMs = Number.isFinite(sample.hourlyProcessingMs) && sample.hourlyProcessingMs >= 0
          ? sample.hourlyProcessingMs
          : 0;
        hourlyLatencies.push(hourlyWait + processingMs);
      }
    }
  }

  const shadowSummary = summarize(shadowLatencies);
  const hourlySummary = summarize(hourlyLatencies);

  const meetsUnderTwoMinTarget =
    shadowSummary.count === 0 ? UNKNOWN : shadowSummary.p95 < targetMs;

  const medianSpeedupFactor =
    shadowSummary.median !== UNKNOWN &&
    hourlySummary.median !== UNKNOWN &&
    shadowSummary.median > 0
      ? Math.round((hourlySummary.median / shadowSummary.median) * 100) / 100
      : UNKNOWN;

  return Object.freeze({
    sampleCount: shadowSummary.count,
    targetResponseMs: targetMs,
    pollIntervalMs,
    shadowResponseMs: shadowSummary,
    hourlyBaselineMs: hourlySummary,
    meetsUnderTwoMinTarget,
    medianSpeedupFactor,
    tenXHypothesisStatus: 'hypothesis_not_production_claim'
  });
}
