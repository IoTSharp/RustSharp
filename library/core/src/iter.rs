use crate::option::Option;

/// Associates a core-v1 iterator state with its item type.
pub trait Iterator {
    type Item;

    /// Pulls one item and returns the advanced state.
    fn next(state: Self) -> (Option<Self::Item>, Self);
}

/// Converts a value into an iterator state.
pub trait IntoIterator {
    type Item;
    type IntoIter;

    fn into_iter(source: Self) -> Self::IntoIter;
}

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

impl<T> Iterator for Once<T> {
    type Item = T;

    fn next(state: Once<T>) -> (Option<T>, Once<T>) {
        crate::iter::next(state)
    }
}

impl<T, U> Iterator for Map<T, U> {
    type Item = U;

    fn next(state: Map<T, U>) -> (Option<U>, Map<T, U>) {
        next_map(state)
    }
}

impl<T> Iterator for Chain<T> {
    type Item = T;

    fn next(state: Chain<T>) -> (Option<T>, Chain<T>) {
        next_chain(state)
    }
}

impl<T, U> Iterator for MapChain<T, U> {
    type Item = U;

    fn next(state: MapChain<T, U>) -> (Option<U>, MapChain<T, U>) {
        next_map_chain(state)
    }
}

impl<T> IntoIterator for Once<T> {
    type Item = T;
    type IntoIter = Once<T>;

    fn into_iter(source: Once<T>) -> Once<T> { source }
}

impl<T, U> IntoIterator for Map<T, U> {
    type Item = U;
    type IntoIter = Map<T, U>;

    fn into_iter(source: Map<T, U>) -> Map<T, U> { source }
}

impl<T> IntoIterator for Chain<T> {
    type Item = T;
    type IntoIter = Chain<T>;

    fn into_iter(source: Chain<T>) -> Chain<T> { source }
}

impl<T, U> IntoIterator for MapChain<T, U> {
    type Item = U;
    type IntoIter = MapChain<T, U>;

    fn into_iter(source: MapChain<T, U>) -> MapChain<T, U> { source }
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
