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

    pub fn is_ok(&self) -> bool {
        match self {
            Result::Ok(_) => true,
            Result::Err(_) => false,
        }
    }

    pub fn map<U>(self, mapper: fn(T) -> U) -> Result<U, E> {
        match self {
            Result::Ok(item) => Result::Ok(mapper(item)),
            Result::Err(error) => Result::Err(error),
        }
    }

    pub fn and_then<U>(self, mapper: fn(T) -> Result<U, E>) -> Result<U, E> {
        match self {
            Result::Ok(item) => mapper(item),
            Result::Err(error) => Result::Err(error),
        }
    }

    pub fn map_err<F>(self, mapper: fn(E) -> F) -> Result<T, F> {
        match self {
            Result::Ok(item) => Result::Ok(item),
            Result::Err(error) => Result::Err(mapper(error)),
        }
    }

    pub fn unwrap_or(self, fallback: T) -> T {
        match self {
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
    value.is_ok()
}

pub fn unwrap_or<T, E>(value: Result<T, E>, fallback: T) -> T {
    Result::unwrap_or(value, fallback)
}
