use crate::option::Option;

/// Associates a core-v1 iterator state with its item type.
pub trait Iterator {
    type Item;
}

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

/// An iterator over two consecutive zero-or-one item sources.
pub struct Chain<T> {
    front: Option<T>,
    back: Option<T>,
}

/// A deferred mapping of a chained source.
pub struct MapChain<T, U> {
    source: Chain<T>,
    mapper: fn(T) -> U,
}

impl<T> Iterator for Once<T> { type Item = T; }
impl<T, U> Iterator for Map<T, U> { type Item = U; }
impl<T> Iterator for Chain<T> { type Item = T; }
impl<T, U> Iterator for MapChain<T, U> { type Item = U; }
impl<T> IntoIterator for Once<T> {}
impl<T, U> IntoIterator for Map<T, U> {}
impl<T> IntoIterator for Chain<T> {}
impl<T, U> IntoIterator for MapChain<T, U> {}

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
    (map_item(advanced.0, mapper), Map { source: advanced.1, mapper: mapper })
}

pub fn chain<T>(front: Once<T>, back: Once<T>) -> Chain<T> {
    Chain { front: front.item, back: back.item }
}

pub fn next_chain<T>(iterator: Chain<T>) -> (Option<T>, Chain<T>) {
    match iterator.front {
        Option::Some(item) => (Option::Some(item), Chain { front: iterator.back, back: Option::None }),
        Option::None => (iterator.back, Chain { front: Option::None, back: Option::None }),
    }
}

pub fn map_chain<T, U>(source: Chain<T>, mapper: fn(T) -> U) -> MapChain<T, U> {
    MapChain { source: source, mapper: mapper }
}

pub fn next_map_chain<T, U>(iterator: MapChain<T, U>) -> (Option<U>, MapChain<T, U>) {
    let mapper = iterator.mapper;
    let advanced = next_chain(iterator.source);
    (map_item(advanced.0, mapper), MapChain { source: advanced.1, mapper: mapper })
}

fn map_item<T, U>(item: Option<T>, mapper: fn(T) -> U) -> Option<U> {
    match item {
        Option::Some(value) => Option::Some(mapper(value)),
        Option::None => Option::None,
    }
}
