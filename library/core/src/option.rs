pub enum Option<T> {
    None,
    Some(T),
}

pub fn none<T>() -> Option<T> {
    Option::None
}

pub fn some<T>(value: T) -> Option<T> {
    Option::Some(value)
}

pub fn is_some<T>(value: Option<T>) -> bool {
    match value {
        Option::Some(_) => true,
        Option::None => false,
    }
}

pub fn unwrap_or<T>(value: Option<T>, fallback: T) -> T {
    match value {
        Option::Some(item) => item,
        Option::None => fallback,
    }
}
