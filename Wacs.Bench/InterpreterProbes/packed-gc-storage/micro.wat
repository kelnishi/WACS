;; Microbenchmarks of element and field access. Each export makes n passes over
;; 1024 elements (or n * 1024 field updates) and returns a checksum.
;;
;; Build: wasm-tools parse micro.wat -o micro.wasm
(module
  (type $bytes (array (mut i8)))
  (type $ints (array (mut i32)))
  (type $box (struct (field $v i32)))
  (type $boxes (array (mut (ref null $box))))
  (type $pt (struct (field $x (mut i32)) (field $y (mut i64))))

  ;; array.get_u and array.set on i8
  (func (export "array_i8") (param $n i32) (result i32)
    (local $i i32) (local $acc i32) (local $a (ref null $bytes))
    (local.set $a (array.new_default $bytes (i32.const 1024)))
    (loop $pass
      (local.set $i (i32.const 0))
      (loop $next
        (local.set $acc
          (i32.add (local.get $acc) (array.get_u $bytes (local.get $a) (local.get $i))))
        (array.set $bytes (local.get $a) (local.get $i) (i32.add (local.get $acc) (local.get $i)))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br_if $next (i32.lt_u (local.get $i) (i32.const 1024))))
      (local.set $n (i32.sub (local.get $n) (i32.const 1)))
      (br_if $pass (local.get $n)))
    (local.get $acc))

  ;; array.get and array.set on i32
  (func (export "array_i32") (param $n i32) (result i32)
    (local $i i32) (local $acc i32) (local $a (ref null $ints))
    (local.set $a (array.new_default $ints (i32.const 1024)))
    (loop $pass
      (local.set $i (i32.const 0))
      (loop $next
        (local.set $acc
          (i32.add (local.get $acc) (array.get $ints (local.get $a) (local.get $i))))
        (array.set $ints (local.get $a) (local.get $i) (i32.add (local.get $acc) (local.get $i)))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br_if $next (i32.lt_u (local.get $i) (i32.const 1024))))
      (local.set $n (i32.sub (local.get $n) (i32.const 1)))
      (br_if $pass (local.get $n)))
    (local.get $acc))

  ;; array.get and array.set on references: each pass reverses the array
  (func (export "array_ref") (param $n i32) (result i32)
    (local $i i32) (local $j i32) (local $a (ref null $boxes)) (local $t (ref null $box))
    (local.set $a (array.new_default $boxes (i32.const 1024)))
    (loop $fill
      (array.set $boxes (local.get $a) (local.get $i) (struct.new $box (local.get $i)))
      (local.set $i (i32.add (local.get $i) (i32.const 1)))
      (br_if $fill (i32.lt_u (local.get $i) (i32.const 1024))))
    (loop $pass
      (local.set $i (i32.const 0))
      (local.set $j (i32.const 1023))
      (loop $next
        (local.set $t (array.get $boxes (local.get $a) (local.get $i)))
        (array.set $boxes (local.get $a) (local.get $i)
          (array.get $boxes (local.get $a) (local.get $j)))
        (array.set $boxes (local.get $a) (local.get $j) (local.get $t))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (local.set $j (i32.sub (local.get $j) (i32.const 1)))
        (br_if $next (i32.lt_u (local.get $i) (local.get $j))))
      (local.set $n (i32.sub (local.get $n) (i32.const 1)))
      (br_if $pass (local.get $n)))
    (struct.get $box $v (array.get $boxes (local.get $a) (i32.const 0))))

  ;; struct.get and struct.set on scalar fields
  (func (export "struct_field") (param $n i32) (result i32)
    (local $i i32) (local $p (ref null $pt))
    (local.set $p (struct.new $pt (i32.const 1) (i64.const 2)))
    (local.set $n (i32.shl (local.get $n) (i32.const 10)))
    (loop $next
      (struct.set $pt $x (local.get $p)
        (i32.add (struct.get $pt $x (local.get $p)) (local.get $i)))
      (struct.set $pt $y (local.get $p)
        (i64.add (struct.get $pt $y (local.get $p))
          (i64.extend_i32_u (struct.get $pt $x (local.get $p)))))
      (local.set $i (i32.add (local.get $i) (i32.const 1)))
      (br_if $next (i32.lt_u (local.get $i) (local.get $n))))
    (i32.xor
      (struct.get $pt $x (local.get $p))
      (i32.wrap_i64 (struct.get $pt $y (local.get $p))))))
