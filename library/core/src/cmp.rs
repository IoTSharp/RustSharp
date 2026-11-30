pub enum Ordering {
    Less,
    Equal,
    Greater,
}

/// Equality of values of the same core-v1 type.
pub trait PartialEq {
    fn eq(left: Self, right: Self) -> bool;
}

/// Marker for types whose equality is an equivalence relation.
pub trait Eq: PartialEq {}

/// Total ordering of values of the same core-v1 type.
pub trait Ord: Eq {
    fn cmp(left: Self, right: Self) -> Ordering;
}

impl PartialEq for bool {
    fn eq(left: bool, right: bool) -> bool { left == right }
}

impl PartialEq for i32 {
    fn eq(left: i32, right: i32) -> bool { eq_i32(left, right) }
}

impl PartialEq for u32 {
    fn eq(left: u32, right: u32) -> bool { left == right }
}

impl PartialEq for usize {
    fn eq(left: usize, right: usize) -> bool { left == right }
}

impl Eq for bool {}
impl Eq for i32 {}
impl Eq for u32 {}
impl Eq for usize {}

impl Ord for bool {
    fn cmp(left: bool, right: bool) -> Ordering { cmp_bool(left, right) }
}

impl Ord for i32 {
    fn cmp(left: i32, right: i32) -> Ordering { cmp_i32(left, right) }
}

impl Ord for u32 {
    fn cmp(left: u32, right: u32) -> Ordering { cmp_u32(left, right) }
}

impl Ord for usize {
    fn cmp(left: usize, right: usize) -> Ordering { cmp_usize(left, right) }
}

pub fn eq_i32(left: i32, right: i32) -> bool {
    left == right
}

pub fn cmp_i32(left: i32, right: i32) -> Ordering {
    if left < right {
        Ordering::Less
    } else if left > right {
        Ordering::Greater
    } else {
        Ordering::Equal
    }
}

pub fn cmp_bool(left: bool, right: bool) -> Ordering {
    if left == right {
        Ordering::Equal
    } else if left {
        Ordering::Greater
    } else {
        Ordering::Less
    }
}

pub fn cmp_u32(left: u32, right: u32) -> Ordering {
    if left < right {
        Ordering::Less
    } else if left > right {
        Ordering::Greater
    } else {
        Ordering::Equal
    }
}

pub fn cmp_usize(left: usize, right: usize) -> Ordering {
    if left < right {
        Ordering::Less
    } else if left > right {
        Ordering::Greater
    } else {
        Ordering::Equal
    }
}
