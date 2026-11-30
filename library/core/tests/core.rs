use core::cmp;
use core::cmp::{Ord, Ordering, PartialEq};
use core::fmt;
use core::hash;
use core::iter;
use core::option;
use core::option::Option;
use core::result;
use core::result::Result;

fn to_result(value: Option<i32>) -> Result<i32, bool> {
    match value {
        Option::Some(item) => result::ok::<i32, bool>(item),
        Option::None => result::err::<i32, bool>(true),
    }
}

fn increment_some(value: Option<i32>) -> Option<i32> {
    let item = value?;
    Option::Some(item + 1)
}

fn check_positive(value: Result<i32, bool>) -> Result<bool, bool> {
    let item = value?;
    Result::Ok(item > 0)
}

fn double_with_trace(item: i32) -> i32 {
    println!("mapper invoked");
    item * 2
}

fn is_positive(item: i32) -> bool {
    item > 0
}

fn some_positive(item: i32) -> Option<bool> {
    println!("option mapper invoked");
    if item > 0 { Option::Some(true) } else { Option::None }
}

fn checked_positive(item: i32) -> Result<bool, bool> {
    println!("result mapper invoked");
    if item > 0 { Result::Ok(true) } else { Result::Err(false) }
}

fn error_code(error: bool) -> i32 {
    println!("error mapper invoked");
    if error { 2 } else { 1 }
}

fn trait_next<I: iter::Iterator>(state: I) -> (Option<<I as iter::Iterator>::Item>, I) {
    <I as iter::Iterator>::next(state)
}

fn trait_into_iter<I: iter::IntoIterator>(state: I) -> <I as iter::IntoIterator>::IntoIter {
    <I as iter::IntoIterator>::into_iter(state)
}

fn basic_values() {
    let some: Option<i32> = option::some(7);
    let none: Option<i32> = option::none::<i32>();
    println!("{}", option::is_some(some));
    println!("{}", option::is_some(none));

    let present: Result<i32, bool> = to_result(option::some(11));
    println!("{}", result::is_ok(present));
    let absent: Result<i32, bool> = to_result(Option::None);
    println!("{}", result::is_ok(absent));

    let ok: Result<i32, bool> = to_result(Option::Some(23));
    let err: Result<i32, bool> = to_result(Option::None);
    let number = match ok {
        Result::Ok(value) if value == 0 => 99,
        Result::Ok(value) => value,
        Result::Err(_) => 0,
    };
    let missing = match err {
        Result::Ok(_) => false,
        Result::Err(error) => error,
    };
    println!("{}", number);
    println!("{}", missing);

    println!("{}", Option::is_some(Option::some(7)));
    println!("{}", Option::unwrap_or(Option::<i32>::none(), 9));
    println!("{}", Result::is_ok(Result::<i32, bool>::ok(11)));
    println!("{}", Result::unwrap_or(Result::<i32, bool>::err(false), 13));

    println!("{}", cmp::eq_i32(20, 20));
    let order = match cmp::cmp_i32(1, 3) {
        Ordering::Less => 1,
        Ordering::Equal => 2,
        Ordering::Greater => 3,
    };
    println!("{}", order);
    fmt::write(17);
    fmt::write_debug(false);
}

fn basic_iteration() {
    let first = iter::next(iter::once(25));
    let item = match first.0 {
        Option::Some(value) => value,
        Option::None => 0,
    };
    println!("{}", item);
    let exhausted = iter::next(first.1);
    println!("{}", option::is_some(exhausted.0));
    let empty = iter::next(iter::empty::<i32>());
    println!("{}", option::is_some(empty.0));
}

fn enum_combinators() {
    println!("{}", Option::Some(40).unwrap_or(0));
    println!("{}", Result::<i32, bool>::Err(false).unwrap_or(41));
    println!("{}", increment_some(Option::Some(41)).unwrap_or(0));
    println!("{}", increment_some(Option::None).unwrap_or(43));
    println!("{}", check_positive(Result::Ok(1)).unwrap_or(false));
    let propagated = match check_positive(Result::Err(false)) {
        Result::Ok(_) => true,
        Result::Err(error) => error,
    };
    println!("{}", propagated);
    println!("{}", Option::some(4).map::<bool>(is_positive).unwrap_or(false));
    println!("{}", Option::<i32>::None.map::<i32>(double_with_trace).unwrap_or(44));
    println!("{}", Result::<i32, bool>::Ok(6).map::<bool>(is_positive).unwrap_or(false));
    println!("{}", Result::<i32, bool>::Err(false).map::<i32>(double_with_trace).unwrap_or(45));
    let predicate_option = Option::Some(46);
    println!("{}", predicate_option.is_some() && Option::is_some(&predicate_option));
    println!("{}", predicate_option.unwrap_or(0));
    let predicate_result = Result::<i32, bool>::Ok(47);
    println!("{}", predicate_result.is_ok() && Result::is_ok(&predicate_result));
    println!("{}", predicate_result.unwrap_or(0));

    println!("{}", Option::Some(1).and_then(some_positive).unwrap_or(false));
    println!("{}", Option::<i32>::None.and_then(some_positive).unwrap_or(false));
    println!("{}", Result::<i32, bool>::Ok(1).and_then(checked_positive).unwrap_or(false));
    println!("{}", Result::<i32, bool>::Err(true).and_then(checked_positive).unwrap_or(false));
    println!("{}", Result::<i32, bool>::Ok(48).map_err(error_code).unwrap_or(0));
    let mapped_error = match Result::<i32, bool>::Err(true).map_err(error_code) {
        Result::Err(error) => error,
        Result::Ok(_) => 0,
    };
    println!("{}", mapped_error);
}

fn mapped_iteration() {
    let mapped = iter::map(iter::once(7), double_with_trace);
    println!("adapter constructed");
    let mapped_first = iter::next_map(iter::into_iter(mapped));
    println!("{}", mapped_first.0.unwrap_or(0));
    let mapped_end = iter::next_map(mapped_first.1);
    println!("{}", option::is_some(mapped_end.0));
    let mapped_empty = iter::next_map(iter::map(iter::empty::<i32>(), double_with_trace));
    println!("{}", option::is_some(mapped_empty.0));

    let chain = iter::chain(iter::once(2), iter::once(3));
    let mapped_chain = iter::map_chain(chain, double_with_trace);
    println!("chain constructed");
    let chain_first = trait_next(trait_into_iter(mapped_chain));
    let item: <iter::MapChain<i32, i32> as iter::Iterator>::Item = chain_first.0.unwrap_or(0);
    println!("{}", item);
    let chain_second = trait_next(chain_first.1);
    println!("{}", chain_second.0.unwrap_or(0));
    let chain_end = iter::next_map_chain(chain_second.1);
    println!("{}", option::is_some(chain_end.0));
    let chain_gap = iter::next_chain(iter::chain(iter::empty::<i32>(), iter::once(5)));
    println!("{}", chain_gap.0.unwrap_or(0));
}

fn scalar_traits() {
    let max: u32 = 4294967295u32;
    let wide: usize = 9223372036854775808usize;
    println!("{}", max);
    println!("{:?}", wide);
    let above = match cmp::cmp_u32(max, 1u32) {
        Ordering::Greater => true,
        _ => false,
    };
    let also_above = match cmp::cmp_usize(wide, 1usize) {
        Ordering::Greater => true,
        _ => false,
    };
    println!("{}", above && also_above);
    println!("{}", hash::finish(hash::write_i32(hash::new(), -42)));
    println!("{}", hash::finish(hash::new()));
    println!("{}", hash::finish(hash::write_u32(hash::new(), max)));
    let prefix = hash::write_bool(hash::new(), true);
    println!("{}", hash::finish(hash::write_i32(prefix, -42)));
    println!("{}", <u32 as PartialEq>::eq(max, max));
    let trait_order = match <usize as Ord>::cmp(wide, 1usize) {
        Ordering::Greater => true,
        _ => false,
    };
    println!("{}", trait_order);
    let trait_hash = <i32 as hash::Hash>::hash(-42, hash::new());
    println!("{}", <hash::DefaultHasher as hash::Hasher>::finish(trait_hash));
    let formatted = fmt::format(-17);
    println!("{}", formatted);
    let formatted_unsigned = fmt::format(4294967295u32);
    println!("{}", formatted_unsigned);
    let formatted_utf8 = format!("{}", "核运行");
    println!("{}", formatted_utf8);
    println!("{}", "核运行");
}

fn main() {
    basic_values();
    basic_iteration();
    enum_combinators();
    mapped_iteration();
    scalar_traits();
}
