pub enum Option<T> {
    None,
    Some(T),
}

impl<T> Option<T> {
    pub fn none() -> Option<T> {
        Option::None
    }

    pub fn some(value: T) -> Option<T> {
        Option::Some(value)
    }

    pub fn is_some(value: Option<T>) -> bool {
        match value {
            Option::Some(_) => true,
            Option::None => false,
        }
    }

    pub fn unwrap_or(value: Option<T>, fallback: T) -> T {
        match value {
            Option::Some(item) => item,
            Option::None => fallback,
        }
    }
}

pub fn none<T>() -> Option<T> {
    Option::none()
}

pub fn some<T>(value: T) -> Option<T> {
    Option::some(value)
}

pub fn is_some<T>(value: Option<T>) -> bool {
    Option::is_some(value)
}

pub fn unwrap_or<T>(value: Option<T>, fallback: T) -> T {
    Option::unwrap_or(value, fallback)
}
