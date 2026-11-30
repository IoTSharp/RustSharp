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

    pub fn is_some(&self) -> bool {
        match self {
            Option::Some(_) => true,
            Option::None => false,
        }
    }

    pub fn map<U>(self, mapper: fn(T) -> U) -> Option<U> {
        match self {
            Option::Some(item) => Option::Some(mapper(item)),
            Option::None => Option::None,
        }
    }

    pub fn and_then<U>(self, mapper: fn(T) -> Option<U>) -> Option<U> {
        match self {
            Option::Some(item) => mapper(item),
            Option::None => Option::None,
        }
    }

    pub fn unwrap_or(self, fallback: T) -> T {
        match self {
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
    value.is_some()
}

pub fn unwrap_or<T>(value: Option<T>, fallback: T) -> T {
    Option::unwrap_or(value, fallback)
}
