//! Delay and loss estimators (the plugin's `Estimators.cs`).

/// Scalar Kalman filter for a slowly drifting value (random walk model).
#[derive(Debug, Default, Clone)]
pub struct Kalman {
    pub value: f64,
    pub variance: f64,
    pub has_value: bool,
}

impl Kalman {
    pub fn reset(&mut self, value: f64, variance: f64) {
        self.value = value;
        self.variance = variance;
        self.has_value = true;
    }

    pub fn update(&mut self, measurement: f64, q: f64, r: f64) -> f64 {
        if !self.has_value {
            self.reset(measurement, r);
            return self.value;
        }
        let p = self.variance + q;
        let k = p / (p + r);
        self.value += k * (measurement - self.value);
        self.variance = (1.0 - k) * p;
        self.value
    }
}

const BASE_BUCKETS: usize = 10;
const BASE_BUCKET_MS: f64 = 1000.0;
const SAMPLE_COUNT: usize = 4096;
const SAMPLE_WINDOW_MS: f64 = 10_000.0;
const MIN_SAMPLES: usize = 20;

/// The delay variation of the received packets: each packet's delay (receive minus send time,
/// the clocks are not synchronized) over the smallest one of the last 10 s.
pub struct DelayEstimator {
    bucket_min: [f64; BASE_BUCKETS],
    bucket_id: [i64; BASE_BUCKETS],
    samples: Vec<f32>,
    sample_times: Vec<f64>,
    sorted: Vec<f32>,
    filter: Kalman,
    sample_next: usize,
    sample_fill: usize,
    new_samples: usize,
    pub base: f64,
    pub raw_p99: f64,
}

impl Default for DelayEstimator {
    fn default() -> Self {
        Self {
            bucket_min: [0.0; BASE_BUCKETS],
            bucket_id: [-1; BASE_BUCKETS],
            samples: vec![0.0; SAMPLE_COUNT],
            sample_times: vec![0.0; SAMPLE_COUNT],
            sorted: Vec::with_capacity(SAMPLE_COUNT),
            filter: Kalman::default(),
            sample_next: 0,
            sample_fill: 0,
            new_samples: 0,
            base: f64::NAN,
            raw_p99: 0.0,
        }
    }
}

impl DelayEstimator {
    /// The smoothed P99 of the jitter in milliseconds.
    pub fn p99(&self) -> f64 {
        if self.filter.has_value { self.filter.value.max(0.0) } else { 0.0 }
    }

    pub fn add(&mut self, delay_ms: f64, now_ms: f64) {
        let id = (now_ms / BASE_BUCKET_MS).floor() as i64;
        let slot = id.rem_euclid(BASE_BUCKETS as i64) as usize;
        if self.bucket_id[slot] != id {
            self.bucket_id[slot] = id;
            self.bucket_min[slot] = delay_ms;
        } else if delay_ms < self.bucket_min[slot] {
            self.bucket_min[slot] = delay_ms;
        }
        let mut b = f64::INFINITY;
        for i in 0..BASE_BUCKETS {
            if self.bucket_id[i] > id - BASE_BUCKETS as i64 && self.bucket_min[i] < b {
                b = self.bucket_min[i];
            }
        }
        self.base = b;
        self.samples[self.sample_next] = (delay_ms - b) as f32;
        self.sample_times[self.sample_next] = now_ms;
        self.sample_next = (self.sample_next + 1) % SAMPLE_COUNT;
        if self.sample_fill < SAMPLE_COUNT {
            self.sample_fill += 1;
        }
        self.new_samples += 1;
    }

    /// A few times a second: the P99 of the last 10 s, filtered.
    pub fn update(&mut self, kalman_ratio: f64, now_ms: f64) {
        if self.new_samples == 0 {
            return;
        }
        self.new_samples = 0;
        self.sorted.clear();
        for i in 0..self.sample_fill {
            if now_ms - self.sample_times[i] <= SAMPLE_WINDOW_MS {
                self.sorted.push(self.samples[i]);
            }
        }
        let count = self.sorted.len();
        if count < MIN_SAMPLES {
            return;
        }
        self.sorted.sort_by(f32::total_cmp);
        let index = ((0.99 * count as f64).ceil() as i64 - 1).clamp(0, count as i64 - 1) as usize;
        self.raw_p99 = (self.sorted[index] as f64).max(0.0);
        // Rising delay is followed 10 times faster than falling: underestimating it loses packets,
        // overestimating it only adds latency.
        let r = if self.raw_p99 > self.filter.value { kalman_ratio / 10.0 } else { kalman_ratio };
        self.filter.update(self.raw_p99, 1.0, r);
    }
}

/// Smooths the loss rate of each report interval.
#[derive(Default)]
pub struct LossEstimator {
    filter: Kalman,
}

const PROCESS_NOISE: f64 = 0.005 * 0.005;

impl LossEstimator {
    pub fn loss(&self) -> f64 {
        if self.filter.has_value { self.filter.value.clamp(0.0, 1.0) } else { 0.0 }
    }

    pub fn seed(&mut self, loss: f64) {
        self.filter.reset(loss, PROCESS_NOISE);
    }

    pub fn add(&mut self, expected: i64, missing: i64) {
        if expected <= 0 {
            return;
        }
        let p = missing as f64 / expected as f64;
        let guess = if self.filter.has_value { self.loss() } else { p };
        let variance = (guess * (1.0 - guess)).max(0.01) / expected as f64;
        self.filter.update(p, PROCESS_NOISE, variance);
    }
}
