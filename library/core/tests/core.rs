use core::cmp;
use core::cmp::Ordering;
use core::fmt;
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

fn main() {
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
