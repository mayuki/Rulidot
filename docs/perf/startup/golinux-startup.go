// In-process start-up of go-linux, the same steps as rulidot-startup.cs: linux.New, vm.Exec("true") x 21, vm.Snapshot of
// the fourth machine, linux.Restore x 3.
//
//   (in a directory of its own, with this file as main.go) go mod init gobench && go get github.com/goccy/go-linux@14f4f8e && go build -o gobench . && ./gobench
//
package main

import (
	"context"
	"fmt"
	"log"
	"sort"
	"time"

	linux "github.com/goccy/go-linux"
)

func main() {
	ctx := context.Background()
	for m := 1; m <= 4; m++ {
		t0 := time.Now()
		vm, err := linux.New(linux.Config{})
		if err != nil { log.Fatal(err) }
		newd := time.Since(t0)
		if _, err := vm.Exec(ctx, "true"); err != nil { log.Fatal(err) }
		first := time.Since(t0)
		var lat []float64
		for i := 0; i < 20; i++ {
			s := time.Now()
			if _, err := vm.Exec(ctx, "true"); err != nil { log.Fatal(err) }
			lat = append(lat, float64(time.Since(s).Microseconds())/1000)
		}
		sort.Float64s(lat)
		fmt.Printf("machine %d: New %d ms, first exec result %d ms, exec median %.1f ms (min %.1f)\n", m, newd.Milliseconds(), first.Milliseconds(), lat[10], lat[0])
		if m == 4 {
			s := time.Now()
			snap, err := vm.Snapshot(ctx)
			if err != nil { log.Fatal(err) }
			fmt.Printf("snapshot %d ms\n", time.Since(s).Milliseconds())
			vm.Close()
			for k := 1; k <= 3; k++ {
				s := time.Now()
				r, err := linux.Restore(snap, linux.Config{})
				if err != nil { log.Fatal(err) }
				a := time.Since(s)
				if _, err := r.Exec(ctx, "true"); err != nil { log.Fatal(err) }
				fmt.Printf("restore %d: Restore %.1f ms, first exec result %.1f ms\n", k, float64(a.Microseconds())/1000, float64(time.Since(s).Microseconds())/1000)
				r.Close()
			}
		} else {
			vm.Close()
		}
	}
}
