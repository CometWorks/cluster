//! Reed-Solomon erasure code over GF(2^8) with a Cauchy matrix, and the redundancy policy
//! (the plugin's `ReedSolomon.cs` and `Policy.cs`). The parity must match the plugin's bit for
//! bit: the polynomial, the coefficients and the shard layout are the wire format.

use std::sync::OnceLock;

pub const MAX_DATA: usize = 192;
pub const MAX_PARITY: usize = 64;

/// GF(2^8) with x^8 + x^4 + x^3 + x^2 + 1 (0x11D).
struct Tables {
    exp: [u8; 512],
    log: [u8; 256],
    /// Indexed by `(a << 8) | b`.
    mul: Vec<u8>,
}

fn tables() -> &'static Tables {
    static TABLES: OnceLock<Tables> = OnceLock::new();
    TABLES.get_or_init(|| {
        let mut exp = [0u8; 512];
        let mut log = [0u8; 256];
        let mut x: u32 = 1;
        for (i, e) in exp.iter_mut().take(255).enumerate() {
            *e = x as u8;
            log[x as usize] = i as u8;
            x <<= 1;
            if x & 0x100 != 0 {
                x ^= 0x11D;
            }
        }
        for i in 255..512 {
            exp[i] = exp[i - 255];
        }
        let mut mul = vec![0u8; 256 * 256];
        for a in 1..256 {
            for b in 1..256 {
                mul[(a << 8) | b] = exp[log[a] as usize + log[b] as usize];
            }
        }
        Tables { exp, log, mul }
    })
}

fn multiply(a: u8, b: u8) -> u8 {
    tables().mul[((a as usize) << 8) | b as usize]
}

fn inverse(a: u8) -> u8 {
    let t = tables();
    t.exp[255 - t.log[a as usize] as usize]
}

/// `dst ^= c * src`.
fn multiply_add(dst: &mut [u8], src: &[u8], c: u8) {
    match c {
        0 => {}
        1 => dst.iter_mut().zip(src).for_each(|(d, s)| *d ^= s),
        _ => {
            let row = &tables().mul[(c as usize) << 8..][..256];
            dst.iter_mut().zip(src).for_each(|(d, s)| *d ^= row[*s as usize]);
        }
    }
}

/// Parity row j uses x_j = j, data column i uses y_i = MAX_PARITY + i; disjoint, so never zero.
fn coefficient(parity: usize, data: usize) -> u8 {
    inverse((parity ^ (MAX_PARITY + data)) as u8)
}

/// Parity shard `j` over `data` (each at least `length` bytes) into `out`.
pub fn encode(data: &[Vec<u8>], length: usize, j: usize, out: &mut Vec<u8>) {
    let start = out.len();
    out.resize(start + length, 0);
    for (i, shard) in data.iter().enumerate() {
        multiply_add(&mut out[start..], &shard[..length], coefficient(j, i));
    }
}

/// Rebuilds the missing data shards in place; false if fewer than n shards are there.
pub fn reconstruct(data: &mut [Option<Vec<u8>>], parity: &[Option<Vec<u8>>], length: usize) -> bool {
    let missing: Vec<usize> = (0..data.len()).filter(|&i| data[i].is_none()).collect();
    if missing.is_empty() {
        return true;
    }
    let rows: Vec<usize> = (0..parity.len()).filter(|&j| parity[j].is_some()).take(missing.len()).collect();
    if rows.len() < missing.len() {
        return false;
    }
    let e = missing.len();
    let syndromes: Vec<Vec<u8>> = rows
        .iter()
        .map(|&row| {
            let mut s = parity[row].as_ref().unwrap()[..length].to_vec();
            for (i, shard) in data.iter().enumerate() {
                if let Some(shard) = shard {
                    multiply_add(&mut s, &shard[..length], coefficient(row, i));
                }
            }
            s
        })
        .collect();
    let mut a: Vec<Vec<u8>> = rows.iter().map(|&r| missing.iter().map(|&c| coefficient(r, c)).collect()).collect();
    let inv = invert(&mut a, e);
    for (c, &column) in missing.iter().enumerate() {
        let mut shard = vec![0u8; length];
        for (r, syndrome) in syndromes.iter().enumerate() {
            multiply_add(&mut shard, syndrome, inv[c][r]);
        }
        data[column] = Some(shard);
    }
    true
}

/// Gauss-Jordan in GF(2^8); every square Cauchy submatrix is invertible.
fn invert(a: &mut [Vec<u8>], n: usize) -> Vec<Vec<u8>> {
    let mut inv: Vec<Vec<u8>> = (0..n).map(|i| (0..n).map(|k| (i == k) as u8).collect()).collect();
    for col in 0..n {
        let pivot = (col..n).find(|&p| a[p][col] != 0).unwrap_or(col);
        a.swap(col, pivot);
        inv.swap(col, pivot);
        let scale = inverse(a[col][col]);
        for k in 0..n {
            a[col][k] = multiply(a[col][k], scale);
            inv[col][k] = multiply(inv[col][k], scale);
        }
        for row in 0..n {
            let f = a[row][col];
            if row == col || f == 0 {
                continue;
            }
            for k in 0..n {
                a[row][k] ^= multiply(f, a[col][k]);
                inv[row][k] ^= multiply(f, inv[col][k]);
            }
        }
    }
    inv
}

/// Fraction of the data packets still lost after decoding n data and m parity packets with
/// independent loss p.
pub fn residual_loss(n: usize, m: usize, p: f64) -> f64 {
    if p <= 0.0 {
        return 0.0;
    }
    if m == 0 || p >= 1.0 {
        return p;
    }
    p * binomial_tail(n + m - 1, m, p)
}

/// Smallest parity count reaching the target, at most `max_parity`.
pub fn parity_count(n: usize, p: f64, target: f64, max_parity: usize) -> usize {
    (0..max_parity).find(|&m| residual_loss(n, m, p) <= target).unwrap_or(max_parity)
}

/// Copies of each packet, the original included, so that all are lost with at most `target`.
pub fn copy_count(p: f64, target: f64, max_copies: i32) -> i32 {
    if max_copies < 2 {
        return 1;
    }
    if p <= 0.0 || p >= 1.0 {
        return if p >= 1.0 { max_copies } else { 2 };
    }
    let c = (target.ln() / p.ln()).ceil() as i32;
    c.clamp(2, max_copies)
}

/// P(X >= k) for X ~ Binomial(n, p).
fn binomial_tail(n: usize, k: usize, p: f64) -> f64 {
    if k == 0 {
        return 1.0;
    }
    if k > n {
        return 0.0;
    }
    let q = 1.0 - p;
    let mut term = q.powi(n as i32);
    let mut below = 0.0;
    for i in 0..k {
        below += term;
        term *= (n - i) as f64 / (i + 1) as f64 * p / q;
    }
    (1.0 - below).max(0.0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn any_n_of_n_plus_m_rebuild_the_group() {
        let n = 7;
        let length = 40;
        let data: Vec<Vec<u8>> = (0..n).map(|i| (0..length).map(|b| (i * 31 + b * 7) as u8).collect()).collect();
        let parity: Vec<Option<Vec<u8>>> = (0..3)
            .map(|j| {
                let mut out = Vec::new();
                encode(&data, length, j, &mut out);
                Some(out)
            })
            .collect();
        for lost in [[0usize, 3, 6], [1, 2, 5], [4, 5, 6]] {
            let mut shards: Vec<Option<Vec<u8>>> = data.iter().cloned().map(Some).collect();
            for &i in &lost {
                shards[i] = None;
            }
            assert!(reconstruct(&mut shards, &parity, length));
            for i in 0..n {
                assert_eq!(shards[i].as_deref(), Some(&data[i][..]), "shard {i} with {lost:?} lost");
            }
        }
        let mut shards: Vec<Option<Vec<u8>>> = data.iter().cloned().map(Some).collect();
        shards[0] = None;
        shards[1] = None;
        assert!(!reconstruct(&mut shards, &[None, Some(parity[1].clone().unwrap()), None], length), "one parity can't rebuild two");
    }

    /// The plugin's `Gf256` tables and Cauchy coefficients, spot-checked: GF(2^8)/0x11D has
    /// 2 * 0x80 = 0x1D, and the first coefficient is 1/(0 ^ 64).
    #[test]
    fn field_matches_the_plugin() {
        assert_eq!(multiply(2, 0x80), 0x1D);
        assert_eq!(multiply(coefficient(0, 0), 64), 1);
        assert_eq!(multiply(inverse(0x53), 0x53), 1);
    }

    #[test]
    fn policy() {
        assert_eq!(parity_count(10, 0.0, 0.005, 10), 0);
        assert!(parity_count(10, 0.05, 0.005, 10) >= 1);
        assert_eq!(copy_count(0.6, 0.005, 3), 3);
        assert_eq!(copy_count(0.0, 0.005, 3), 2);
        assert!((residual_loss(10, 0, 0.1) - 0.1).abs() < 1e-12);
    }
}
