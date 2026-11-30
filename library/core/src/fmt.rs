pub trait Display {
    fn fmt(value: Self) -> String;
}

pub trait Debug {
    fn fmt(value: Self) -> String;
}

impl Display for bool {
    fn fmt(value: bool) -> String {
        format!("{}", value)
    }
}

impl Display for i32 {
    fn fmt(value: i32) -> String {
        format!("{}", value)
    }
}

impl Display for u32 {
    fn fmt(value: u32) -> String {
        format!("{}", value)
    }
}

impl Display for usize {
    fn fmt(value: usize) -> String {
        format!("{}", value)
    }
}

impl Debug for bool {
    fn fmt(value: bool) -> String {
        format!("{:?}", value)
    }
}

impl Debug for i32 {
    fn fmt(value: i32) -> String {
        format!("{:?}", value)
    }
}

impl Debug for u32 {
    fn fmt(value: u32) -> String {
        format!("{:?}", value)
    }
}

impl Debug for usize {
    fn fmt(value: usize) -> String {
        format!("{:?}", value)
    }
}

/// Writes one signed decimal integer followed by a newline.
pub fn write(value: i32) {
    println!("{}", <i32 as Display>::fmt(value));
}

/// Writes the debug spelling of a boolean followed by a newline.
pub fn write_debug(value: bool) {
    println!("{}", <bool as Debug>::fmt(value));
}

pub fn write_u32(value: u32) {
    println!("{}", <u32 as Display>::fmt(value));
}

pub fn write_usize(value: usize) {
    println!("{}", <usize as Display>::fmt(value));
}

/// Formats a display value as owned text.
pub fn format<T: Display>(value: T) -> String {
    <T as Display>::fmt(value)
}
