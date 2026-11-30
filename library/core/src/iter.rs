use crate::option::Option;

/// A source-level iterator with at most one item.
pub struct Once<T> {
    item: Option<T>,
}

pub fn empty<T>() -> Once<T> {
    Once { item: Option::None }
}

pub fn once<T>(item: T) -> Once<T> {
    Once { item: Option::Some(item) }
}

/// Consumes the current iterator and returns its item and exhausted state.
pub fn next<T>(iterator: Once<T>) -> (Option<T>, Once<T>) {
    (iterator.item, empty::<T>())
}
