pub enum Result<T, E> {
    Ok(T),
    Err(E),
}

impl<T, E> Result<T, E> {
    pub fn ok(value: T) -> Result<T, E> {
        Result::Ok(value)
    }

    pub fn err(error: E) -> Result<T, E> {
        Result::Err(error)
    }

    pub fn is_ok(value: Result<T, E>) -> bool {
        match value {
            Result::Ok(_) => true,
            Result::Err(_) => false,
        }
    }

    pub fn unwrap_or(value: Result<T, E>, fallback: T) -> T {
        match value {
            Result::Ok(item) => item,
            Result::Err(_) => fallback,
        }
    }
}

pub fn ok<T, E>(value: T) -> Result<T, E> {
    Result::ok(value)
}

pub fn err<T, E>(error: E) -> Result<T, E> {
    Result::err(error)
}

pub fn is_ok<T, E>(value: Result<T, E>) -> bool {
    Result::is_ok(value)
}

pub fn unwrap_or<T, E>(value: Result<T, E>, fallback: T) -> T {
    Result::unwrap_or(value, fallback)
}
