;; A WebAssembly GC workload in four parts, each of which returns a checksum:
;;
;;   strings  builds one long string in an (array (mut i8)) through a growing
;;            buffer, then widens it into an (array (mut i16))
;;   sieve    marks composites in one large (array (mut i8))
;;   refs     fills an array of string references and sorts it
;;   tree     builds and walks binary trees of small structs
;;
;; Every reference type is nullable, so the module needs no ref.as_non_null.
;;
;; Build: wasm-tools parse workload.wat -o workload.wasm
(module
  (type $str (array (mut i8)))
  (type $wstr (array (mut i16)))
  (type $strs (array (mut (ref null $str))))
  (type $node (struct (field $left (ref null $node)) (field $right (ref null $node)) (field $val i32)))
  (type $builder (struct (field $buf (mut (ref null $str))) (field $len (mut i32))))

  (data $sep ", ")
  (data $pre "0x")
  (data $hex "0123456789abcdef")

  (global $seed (mut i32) (i32.const 12345))
  (global $hextab (mut (ref null $str)) (ref.null $str))

  (func $rand (result i32)
    (global.set $seed
      (i32.add (i32.mul (global.get $seed) (i32.const 1103515245)) (i32.const 12345)))
    (i32.and (i32.shr_u (global.get $seed) (i32.const 8)) (i32.const 0xffffff)))

  ;; The decimal digits of n as a new string.
  (func $itoa (param $n i32) (result (ref null $str))
    (local $len i32) (local $t i32) (local $s (ref null $str))
    (local.set $len (i32.const 1))
    (local.set $t (local.get $n))
    (block $done
      (loop $count
        (local.set $t (i32.div_u (local.get $t) (i32.const 10)))
        (br_if $done (i32.eqz (local.get $t)))
        (local.set $len (i32.add (local.get $len) (i32.const 1)))
        (br $count)))
    (local.set $s (array.new_default $str (local.get $len)))
    (local.set $t (local.get $n))
    (loop $fill
      (local.set $len (i32.sub (local.get $len) (i32.const 1)))
      (array.set $str (local.get $s) (local.get $len)
        (i32.add (i32.const 48) (i32.rem_u (local.get $t) (i32.const 10))))
      (local.set $t (i32.div_u (local.get $t) (i32.const 10)))
      (br_if $fill (local.get $len)))
    (local.get $s))

  ;; "0x" and the eight hexadecimal digits of n as a new string.
  (func $to_hex (param $n i32) (result (ref null $str))
    (local $i i32) (local $s (ref null $str))
    (if (ref.is_null (global.get $hextab))
      (then (global.set $hextab (array.new_data $str $hex (i32.const 0) (i32.const 16)))))
    (local.set $s (array.new_default $str (i32.const 10)))
    (array.init_data $str $pre (local.get $s) (i32.const 0) (i32.const 0) (i32.const 2))
    (local.set $i (i32.const 9))
    (loop $digit
      (array.set $str (local.get $s) (local.get $i)
        (array.get_u $str (global.get $hextab) (i32.and (local.get $n) (i32.const 15))))
      (local.set $n (i32.shr_u (local.get $n) (i32.const 4)))
      (local.set $i (i32.sub (local.get $i) (i32.const 1)))
      (br_if $digit (i32.gt_u (local.get $i) (i32.const 1))))
    (local.get $s))

  ;; Appends s to the builder, doubling the buffer when it is full.
  (func $append (param $b (ref null $builder)) (param $s (ref null $str))
    (local $need i32) (local $cap i32) (local $nb (ref null $str))
    (local.set $need
      (i32.add (struct.get $builder $len (local.get $b)) (array.len (local.get $s))))
    (local.set $cap (array.len (struct.get $builder $buf (local.get $b))))
    (if (i32.gt_u (local.get $need) (local.get $cap))
      (then
        (loop $grow
          (local.set $cap (i32.shl (local.get $cap) (i32.const 1)))
          (br_if $grow (i32.gt_u (local.get $need) (local.get $cap))))
        (local.set $nb (array.new_default $str (local.get $cap)))
        (array.copy $str $str
          (local.get $nb) (i32.const 0)
          (struct.get $builder $buf (local.get $b)) (i32.const 0)
          (struct.get $builder $len (local.get $b)))
        (struct.set $builder $buf (local.get $b) (local.get $nb))))
    (array.copy $str $str
      (struct.get $builder $buf (local.get $b)) (struct.get $builder $len (local.get $b))
      (local.get $s) (i32.const 0) (array.len (local.get $s)))
    (struct.set $builder $len (local.get $b) (local.get $need)))

  ;; FNV-1a over the first n bytes of s.
  (func $hash (param $s (ref null $str)) (param $n i32) (result i32)
    (local $i i32) (local $h i32)
    (local.set $h (i32.const 0x811c9dc5))
    (block $done
      (loop $next
        (br_if $done (i32.ge_u (local.get $i) (local.get $n)))
        (local.set $h
          (i32.mul
            (i32.xor (local.get $h) (array.get_u $str (local.get $s) (local.get $i)))
            (i32.const 0x01000193)))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $next)))
    (local.get $h))

  ;; Widens the first n bytes of s to 16 bits and sums them as signed and unsigned.
  (func $widen (param $s (ref null $str)) (param $n i32) (result i32)
    (local $i i32) (local $acc i32) (local $w (ref null $wstr))
    (local.set $w (array.new_default $wstr (local.get $n)))
    (block $done
      (loop $next
        (br_if $done (i32.ge_u (local.get $i) (local.get $n)))
        (array.set $wstr (local.get $w) (local.get $i)
          (i32.mul (array.get_u $str (local.get $s) (local.get $i)) (i32.const 641)))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $next)))
    (local.set $i (i32.const 0))
    (block $done
      (loop $next
        (br_if $done (i32.ge_u (local.get $i) (local.get $n)))
        (local.set $acc
          (i32.add
            (i32.mul (local.get $acc) (i32.const 31))
            (i32.sub
              (array.get_u $wstr (local.get $w) (local.get $i))
              (array.get_s $wstr (local.get $w) (local.get $i)))))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $next)))
    (local.get $acc))

  (func $strings (export "strings") (param $n i32) (result i32)
    (local $i i32) (local $b (ref null $builder))
    (local.set $b
      (struct.new $builder (array.new_default $str (i32.const 16)) (i32.const 0)))
    (block $done
      (loop $next
        (br_if $done (i32.ge_u (local.get $i) (local.get $n)))
        (call $append (local.get $b) (call $itoa (local.get $i)))
        (call $append (local.get $b)
          (array.new_data $str $sep (i32.const 0) (i32.const 2)))
        (if (i32.eqz (i32.and (local.get $i) (i32.const 7)))
          (then
            (call $append (local.get $b) (call $to_hex (call $rand)))))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $next)))
    (i32.xor
      (call $hash
        (struct.get $builder $buf (local.get $b))
        (struct.get $builder $len (local.get $b)))
      (call $widen
        (struct.get $builder $buf (local.get $b))
        (struct.get $builder $len (local.get $b)))))

  ;; Counts the primes below n.
  (func $sieve (export "sieve") (param $n i32) (result i32)
    (local $i i32) (local $j i32) (local $count i32) (local $flags (ref null $str))
    (local.set $flags (array.new $str (i32.const 1) (local.get $n)))
    (local.set $i (i32.const 2))
    (block $done
      (loop $next
        (br_if $done (i32.ge_u (local.get $i) (local.get $n)))
        (if (array.get_u $str (local.get $flags) (local.get $i))
          (then
            (local.set $count (i32.add (local.get $count) (i32.const 1)))
            (local.set $j (i32.shl (local.get $i) (i32.const 1)))
            (block $marked
              (loop $mark
                (br_if $marked (i32.ge_u (local.get $j) (local.get $n)))
                (array.set $str (local.get $flags) (local.get $j) (i32.const 0))
                (local.set $j (i32.add (local.get $j) (local.get $i)))
                (br $mark)))))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $next)))
    (local.get $count))

  ;; Byte-wise comparison; negative, zero or positive.
  (func $cmp (param $a (ref null $str)) (param $b (ref null $str)) (result i32)
    (local $i i32) (local $n i32) (local $d i32)
    (local.set $n (array.len (local.get $a)))
    (if (i32.lt_u (array.len (local.get $b)) (local.get $n))
      (then (local.set $n (array.len (local.get $b)))))
    (block $done
      (loop $next
        (br_if $done (i32.ge_u (local.get $i) (local.get $n)))
        (local.set $d
          (i32.sub
            (array.get_u $str (local.get $a) (local.get $i))
            (array.get_u $str (local.get $b) (local.get $i))))
        (if (local.get $d) (then (return (local.get $d))))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $next)))
    (i32.sub (array.len (local.get $a)) (array.len (local.get $b))))

  (func $qsort (param $a (ref null $strs)) (param $lo i32) (param $hi i32)
    (local $i i32) (local $j i32) (local $p (ref null $str)) (local $t (ref null $str))
    (if (i32.ge_s (local.get $lo) (local.get $hi)) (then (return)))
    (local.set $p
      (array.get $strs (local.get $a)
        (i32.shr_u (i32.add (local.get $lo) (local.get $hi)) (i32.const 1))))
    (local.set $i (local.get $lo))
    (local.set $j (local.get $hi))
    (loop $outer
      (loop $up
        (if (i32.lt_s
              (call $cmp (array.get $strs (local.get $a) (local.get $i)) (local.get $p))
              (i32.const 0))
          (then
            (local.set $i (i32.add (local.get $i) (i32.const 1)))
            (br $up))))
      (loop $down
        (if (i32.gt_s
              (call $cmp (array.get $strs (local.get $a) (local.get $j)) (local.get $p))
              (i32.const 0))
          (then
            (local.set $j (i32.sub (local.get $j) (i32.const 1)))
            (br $down))))
      (if (i32.le_s (local.get $i) (local.get $j))
        (then
          (local.set $t (array.get $strs (local.get $a) (local.get $i)))
          (array.set $strs (local.get $a) (local.get $i)
            (array.get $strs (local.get $a) (local.get $j)))
          (array.set $strs (local.get $a) (local.get $j) (local.get $t))
          (local.set $i (i32.add (local.get $i) (i32.const 1)))
          (local.set $j (i32.sub (local.get $j) (i32.const 1)))))
      (br_if $outer (i32.le_s (local.get $i) (local.get $j))))
    (call $qsort (local.get $a) (local.get $lo) (local.get $j))
    (call $qsort (local.get $a) (local.get $i) (local.get $hi)))

  (func $refs (export "refs") (param $n i32) (result i32)
    (local $i i32) (local $h i32) (local $a (ref null $strs)) (local $s (ref null $str))
    (local.set $a (array.new_default $strs (local.get $n)))
    (block $done
      (loop $next
        (br_if $done (i32.ge_u (local.get $i) (local.get $n)))
        (array.set $strs (local.get $a) (local.get $i) (call $itoa (call $rand)))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $next)))
    (call $qsort (local.get $a)
      (i32.const 0) (i32.sub (local.get $n) (i32.const 1)))
    (local.set $i (i32.const 0))
    (block $done
      (loop $next
        (br_if $done (i32.ge_u (local.get $i) (local.get $n)))
        (local.set $s (array.get $strs (local.get $a) (local.get $i)))
        (local.set $h
          (i32.add
            (i32.mul (local.get $h) (i32.const 31))
            (call $hash (local.get $s) (array.len (local.get $s)))))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $next)))
    (local.get $h))

  (func $make (param $d i32) (result (ref null $node))
    (if (result (ref null $node)) (local.get $d)
      (then
        (struct.new $node
          (call $make (i32.sub (local.get $d) (i32.const 1)))
          (call $make (i32.sub (local.get $d) (i32.const 1)))
          (local.get $d)))
      (else
        (struct.new $node (ref.null $node) (ref.null $node)
          (i32.and (call $rand) (i32.const 255))))))

  (func $sum (param $t (ref null $node)) (result i32)
    (if (result i32) (ref.is_null (local.get $t))
      (then (i32.const 0))
      (else
        (i32.add
          (struct.get $node $val (local.get $t))
          (i32.add
            (call $sum (struct.get $node $left (local.get $t)))
            (call $sum (struct.get $node $right (local.get $t))))))))

  ;; One long-lived tree of the given depth, and iters short-lived trees four levels shallower.
  (func $tree (export "tree") (param $depth i32) (param $iters i32) (result i32)
    (local $i i32) (local $acc i32) (local $keep (ref null $node))
    (local.set $keep (call $make (local.get $depth)))
    (block $done
      (loop $next
        (br_if $done (i32.ge_u (local.get $i) (local.get $iters)))
        (local.set $acc
          (i32.add
            (i32.mul (local.get $acc) (i32.const 31))
            (call $sum (call $make (i32.sub (local.get $depth) (i32.const 4))))))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $next)))
    (i32.xor (local.get $acc) (call $sum (local.get $keep))))

  ;; All four parts at fixed sizes.
  (func $run (export "run") (result i32)
    (i32.xor
      (i32.xor
        (call $strings (i32.const 300000))
        (call $sieve (i32.const 4000000)))
      (i32.xor
        (call $refs (i32.const 60000))
        (call $tree (i32.const 18) (i32.const 40)))))

  ;; The entry Wacs.OpProfile looks for.
  (func (export "_start") (drop (call $run))))
