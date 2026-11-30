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
