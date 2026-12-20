//! 24 kHz mono, streaming time stretch. The synthesis hop is fixed and the
//! analysis hop tracks the requested rate. Match the incoming waveform to
//! the previous tail *across* decoder packets, so pitch and timing stay steady.
const HOP: usize = 480;
const RADIUS: usize = 168;

pub fn trim_lead(samples: &[f32]) -> &[f32] {
    let head = &samples[..samples.len().min(1920)];
    let start = head
        .iter()
        .position(|x| x.abs() >= 0.001)
        .unwrap_or(head.len());
    &samples[start.saturating_sub(360)..]
}

pub struct Stretch {
    rate: f64,
    samples: Vec<f32>,
    base: usize,
    produced: usize,
    tail: [f32; HOP],
}

impl Stretch {
    pub fn new(rate: f64) -> Self {
        Self {
            rate,
            samples: Vec::new(),
            base: 0,
            produced: 0,
            tail: [0.; HOP],
        }
    }
    fn next_input(&self) -> usize {
        (self.produced as f64 * self.rate).round() as usize
    }
    fn match_tail(&self, center: usize) -> usize {
        let mut best = center;
        let mut best_score = f32::NEG_INFINITY;
        // Coarse-to-fine search keeps the CPU work small. Normalization avoids
        // matching louder vowels just because they have higher energy.
        for (radius, stride) in [(RADIUS, 4), (3, 1)] {
            let left = (best - radius).max(center - RADIUS);
            let right = (best + radius).min(center + RADIUS);
            for i in (left..=right).step_by(stride) {
                let candidate = &self.samples[i..i + HOP];
                let mut dot = 0.;
                let mut energy = 1e-12;
                for j in (0..HOP).step_by(2) {
                    dot += candidate[j] * self.tail[j];
                    energy += candidate[j] * candidate[j];
                }
                let d = i.abs_diff(center) as f32 / RADIUS as f32;
                let score = dot / energy.sqrt() * (1. - 0.04 * d * d);
                if score > best_score
                    || (score == best_score && i.abs_diff(center) < best.abs_diff(center))
                {
                    best_score = score;
                    best = i;
                }
            }
        }
        best
    }
    pub fn push(&mut self, samples: &[f32], flush: bool) -> Vec<f32> {
        if self.rate == 1. {
            return samples.to_vec();
        }
        self.samples.extend_from_slice(samples);
        let target = ((self.base + self.samples.len()) as f64 / self.rate).round() as usize;
        if flush {
            self.samples
                .resize(self.samples.len() + 3 * HOP + RADIUS, 0.);
        }
        let mut out = Vec::new();
        while self.produced < target {
            let center = self.next_input() - self.base;
            if center + 2 * HOP + RADIUS > self.samples.len() {
                break;
            }
            let at = if self.produced == 0 {
                0
            } else {
                self.match_tail(center)
            };
            let block = &self.samples[at..at + HOP];
            let size = (target - self.produced).min(HOP);
            if self.produced == 0 {
                out.extend_from_slice(&block[..size])
            } else {
                for (i, &sample) in block.iter().take(size).enumerate() {
                    let w = i as f32 / HOP as f32;
                    out.push(self.tail[i] * (1. - w) + sample * w);
                }
            }
            self.tail
                .copy_from_slice(&self.samples[at + HOP..at + 2 * HOP]);
            self.produced += size;
        }
        let discard = self.next_input().saturating_sub(RADIUS + self.base);
        self.base += discard;
        self.samples.drain(..discard);
        out
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn trim_is_bounded() {
        let mut s = vec![0.; 3000];
        s[800] = 0.3;
        assert_eq!(trim_lead(&s), &s[440..]);
        s[800] = 0.;
        assert_eq!(trim_lead(&s), &s[1560..]);
    }
    #[test]
    fn rate_changes_length_and_not_pitch() {
        let s: Vec<_> = (0..48000)
            .map(|n| (std::f32::consts::TAU * 220. * n as f32 / 24000.).sin())
            .collect();
        for rate in [0.75, 0.9, 1., 1.15, 1.2, 1.35] {
            let mut stream = Stretch::new(rate);
            let mut out = Vec::new();
            for x in s.chunks(587) {
                out.extend(stream.push(x, false));
                assert!(stream.samples.len() <= 2 * HOP + 2 * RADIUS);
            }
            out.extend(stream.push(&[], true));
            let mut once = Stretch::new(rate);
            assert_eq!(out, once.push(&s, true));
            assert_eq!(out.len(), (48000. / rate).round() as usize);
            let cycles = out.windows(2).filter(|x| x[0] <= 0. && x[1] > 0.).count();
            let frequency = cycles as f64 * 24000. / out.len() as f64;
            assert!((frequency - 220.).abs() < 4., "{frequency}");
        }
    }
}
