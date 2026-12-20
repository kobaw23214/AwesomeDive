//! Consecutive immutable linear projections sometimes share the same input.
//! Learn up to two sibling matrices. The prediction only schedules work;
//! consuming an output still requires exact input and projection identity.
use std::{collections::HashMap, hash::Hash};

#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) struct Matrix<K> {
    pub id: K,
    pub addr: u64,
    pub rows: usize,
    pub cols: usize,
}

pub(super) struct Plan<K> {
    siblings: HashMap<K, Vec<Matrix<K>>>,
    root: Option<(K, K)>,
    input: Vec<f32>,
    pending: Vec<(Matrix<K>, Vec<f32>)>,
}

pub(super) enum Step<K> {
    Ready(Vec<f32>),
    Run(Vec<Matrix<K>>),
}

impl<K: Eq + Hash + Copy> Plan<K> {
    pub fn new() -> Self {
        Self {
            siblings: HashMap::new(),
            root: None,
            input: Vec::new(),
            pending: Vec::new(),
        }
    }
    pub fn project(&mut self, x: K, values: &[f32], matrix: Matrix<K>) -> Step<K> {
        if let Some((_, root)) = self.root.filter(|(prev, _)| {
            *prev == x
                && self.input.len() == values.len()
                && self
                    .input
                    .iter()
                    .zip(values)
                    .all(|(a, b)| a.to_bits() == b.to_bits())
        }) {
            if root != matrix.id {
                let peers = self.siblings.entry(root).or_default();
                if peers.len() < 2 && !peers.iter().any(|p| p.id == matrix.id) {
                    peers.push(matrix);
                }
            }
            // One-shot queue. A later repeated call cannot consume an old
            // result twice, even within the same tensor group.
            if let Some(at) = self.pending.iter().position(|(m, _)| *m == matrix) {
                return Step::Ready(self.pending.swap_remove(at).1);
            }
            return Step::Run(vec![matrix]);
        }
        self.root = Some((x, matrix.id));
        self.input.clear();
        self.input.extend_from_slice(values);
        self.pending.clear();
        let mut group = vec![matrix];
        if let Some(siblings) = self.siblings.get(&matrix.id) {
            group.extend(
                siblings
                    .iter()
                    .copied()
                    .filter(|peer| peer.cols == matrix.cols),
            );
        }
        Step::Run(group)
    }

    pub fn split(&mut self, group: &[Matrix<K>], y: &mut Vec<f32>) {
        for peer in group[1..].iter().rev() {
            self.pending.push((*peer, y.split_off(y.len() - peer.rows)));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    const A: Matrix<usize> = Matrix {
        id: 1,
        addr: 100,
        rows: 2,
        cols: 2,
    };
    const B: Matrix<usize> = Matrix {
        id: 2,
        addr: 200,
        rows: 1,
        cols: 2,
    };
    const C: Matrix<usize> = Matrix {
        id: 3,
        addr: 300,
        rows: 3,
        cols: 2,
    };
    fn run(step: Step<usize>) -> Vec<Matrix<usize>> {
        match step {
            Step::Run(group) => group,
            _ => panic!("unexpected cached output"),
        }
    }
    fn trained() -> Plan<usize> {
        let mut p = Plan::new();
        for matrix in [A, B, C] {
            assert_eq!(run(p.project(10, &[1., 0.], matrix)), vec![matrix]);
        }
        let next = run(p.project(11, &[2., 0.], A));
        assert_eq!(next, [A, B, C]);
        let mut y = vec![1., 2., 3., 4., 5., 6.];
        p.split(&next, &mut y);
        assert_eq!(y, [1., 2.]);
        p
    }
    #[test]
    fn never_reuses_different_input_or_weight() {
        assert_eq!(run(trained().project(12, &[2., 0.], B)), [B]);
        assert_eq!(run(trained().project(11, &[7., 0.], B)), [B]);
        assert_eq!(run(trained().project(11, &[2., -0.], B)), [B]);
        let other = Matrix { addr: 201, ..B };
        assert_eq!(run(trained().project(11, &[2., 0.], other)), [other]);
    }
    #[test]
    fn single_use_in_any_order() {
        let mut p = trained();
        let Step::Ready(c) = p.project(11, &[2., 0.], C) else {
            panic!()
        };
        assert_eq!(c, [4., 5., 6.]);
        let Step::Ready(b) = p.project(11, &[2., 0.], B) else {
            panic!()
        };
        assert_eq!(b, [3.]);
        assert_eq!(run(p.project(11, &[2., 0.], B)), [B]);
    }
    #[test]
    fn new_input_discards_stale_siblings() {
        let mut p = trained();
        assert_eq!(run(p.project(12, &[2., 0.], C)), [C]);
        assert_eq!(run(p.project(11, &[2., 0.], B)), [B]);
    }
}
