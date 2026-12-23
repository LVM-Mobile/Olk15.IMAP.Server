.PHONY: up build test smoke down
ARCH = $(shell docker version --format '{{.Server.Arch}}')

up: build
	python3 init.py
	docker compose up --build --wait

build:
	CGO_ENABLED=0 GOOS=linux GOARCH=$(ARCH) go build -trimpath -ldflags="-s -w" -o .local/bin/imap .

test:
	go vet ./...
	go test -race ./...
	dotnet build bridge -c Release

smoke:
	python3 smoke.py

down:
	docker compose down

.PHONY: live stop-live
live: build
	dotnet build bridge -c Release
	python3 init.py --live
	docker compose -f compose.live.yaml up --build --wait

stop-live:
	docker compose -f compose.live.yaml down

.PHONY: integration
integration: build
	dotnet build bridge -c Release
	docker compose -f compose.live.yaml build
	python3 integration.py

.PHONY: test-data verify-data
test-data: build
	dotnet build bridge -c Release
	python3 init.py --test-data
	python3 testdata.py dotnet bridge/bin/Release/net10.0/Bridge.dll --test-data-check
	docker compose -f compose.testdata.yaml up --build --wait
	python3 testdata.py dotnet bridge/bin/Release/net10.0/Bridge.dll --test-data

verify-data:
	python3 verify_testdata.py

.PHONY: audit-test-data
audit-test-data:
	python3 testdata.py dotnet run --project bridge -c Release -- --audit-test-data

.PHONY: desktop-image
desktop-image: build
	docker build --load -f Dockerfile.desktop -t olk15-imap-server:production .

.PHONY: test-pst integration-pst
test-pst:
	dotnet run --project tests/Pst -c Release

integration-pst: build test-pst
	python3 tests/Pst/integration.py
