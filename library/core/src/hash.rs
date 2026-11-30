/// Deterministic FNV-1a state with the core-v1 little-endian integer encoding.
pub struct DefaultHasher {
    state: u64,
}

/// Consumes and returns the deterministic core-v1 state for each value.
pub trait Hash {
    fn hash(value: Self, hasher: DefaultHasher) -> DefaultHasher;
}

/// Consumes a state and returns its completed hash.
pub trait Hasher {
    fn finish(hasher: Self) -> u64;
}

impl Hash for bool {
    fn hash(value: bool, hasher: DefaultHasher) -> DefaultHasher { write_bool(hasher, value) }
}

impl Hash for i32 {
    fn hash(value: i32, hasher: DefaultHasher) -> DefaultHasher { write_i32(hasher, value) }
}

impl Hash for u32 {
    fn hash(value: u32, hasher: DefaultHasher) -> DefaultHasher { write_u32(hasher, value) }
}

impl Hash for usize {
    fn hash(value: usize, hasher: DefaultHasher) -> DefaultHasher { write_usize(hasher, value) }
}

impl Hasher for DefaultHasher {
    fn finish(hasher: DefaultHasher) -> u64 { finish(hasher) }
}

pub fn new() -> DefaultHasher {
    DefaultHasher { state: 14695981039346656037u64 }
}

pub fn finish(hasher: DefaultHasher) -> u64 {
    hasher.state
}

fn mix(state: u64, byte: u32) -> u64 {
    let mixed = state ^ ((byte & 255u32) as u64);
    let word = 4294967296u64;
    let lower = mixed as u32 as u64;
    // 1099511628211 = 2^40 + 435. Retain the low 64 bits by multiplying
    // two 32-bit limbs, keeping each intermediate within the checked range.
    let product = lower * 435u64;
    let upper = (mixed / word) * 435u64 + lower * 256u64 + product / word;
    ((upper as u32 as u64) * word) + (product as u32 as u64)
}

fn word(state: u64, value: u32) -> u64 {
    let state = mix(state, value);
    let state = mix(state, value / 256u32);
    let state = mix(state, value / 65536u32);
    mix(state, value / 16777216u32)
}

pub fn write_bool(hasher: DefaultHasher, value: bool) -> DefaultHasher {
    DefaultHasher { state: mix(hasher.state, value as u32) }
}

pub fn write_i32(hasher: DefaultHasher, value: i32) -> DefaultHasher {
    write_u32(hasher, value as u32)
}

pub fn write_u32(hasher: DefaultHasher, value: u32) -> DefaultHasher {
    DefaultHasher { state: word(hasher.state, value) }
}

pub fn write_usize(hasher: DefaultHasher, value: usize) -> DefaultHasher {
    let value = value as u64;
    let state = word(hasher.state, value as u32);
    DefaultHasher { state: word(state, (value / 4294967296u64) as u32) }
}
