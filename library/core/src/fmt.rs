/// Writes one signed decimal integer followed by a newline.
pub fn write(value: i32) {
    println!("{}", value);
}

/// Writes the debug spelling of a boolean followed by a newline.
pub fn write_debug(value: bool) {
    println!("{:?}", value);
}

pub fn write_u32(value: u32) {
    println!("{}", value);
}

pub fn write_usize(value: usize) {
    println!("{}", value);
}
