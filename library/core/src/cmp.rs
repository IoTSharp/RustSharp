pub enum Ordering {
    Less,
    Equal,
    Greater,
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
