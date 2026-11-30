use crate::option::Option;

/// Marks a core-v1 iterator state.
pub trait Iterator {}

/// Marks states supported by the consuming into_iter adapter.
pub trait IntoIterator {}

/// A source-level iterator with at most one item.
pub struct Once<T> {
    item: Option<T>,
}

/// A deferred mapping of an empty or single-item iterator.
pub struct Map<T, U> {
    source: Once<T>,
    mapper: fn(T) -> U,
}

impl<T> Iterator for Once<T> {}
impl<T, U> Iterator for Map<T, U> {}
impl<T> IntoIterator for Once<T> {}
impl<T, U> IntoIterator for Map<T, U> {}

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

pub fn into_iter<I: IntoIterator>(source: I) -> I {
    source
}

/// Creates the adapter without invoking the mapper.
pub fn map<T, U>(source: Once<T>, mapper: fn(T) -> U) -> Map<T, U> {
    Map { source: source, mapper: mapper }
}

/// Pulls an item and returns the mapped item and the advanced adapter state.
pub fn next_map<T, U>(iterator: Map<T, U>) -> (Option<U>, Map<T, U>) {
    let mapper = iterator.mapper;
    let advanced = next(iterator.source);
    let item = match advanced.0 {
        Option::Some(value) => Option::Some(mapper(value)),
        Option::None => Option::None,
    };
    (item, Map { source: advanced.1, mapper: mapper })
}
