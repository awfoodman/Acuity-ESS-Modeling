#!/bin/bash

# Function to kill background processes on exit
cleanup() {
    echo ""
    echo "Stopping services..."
    kill $(jobs -p) 2>/dev/null
}

# Function to kill process using a specific port
kill_port_process() {
    local PORT=$1
    local PID=$(lsof -t -i:$PORT)
    if [ -n "$PID" ]; then
        echo "Killing process $PID using port $PORT..."
        kill -9 $PID 2>/dev/null || true
    fi
}

# Kill any existing processes on configured port
kill_port_process 6800

# Trap SIGINT (Ctrl+C) and EXIT to run cleanup
trap cleanup SIGINT EXIT

echo "========================================"
echo "        ESS Modeling"
echo "========================================"

echo "Cleaning project..."
dotnet clean Acuity.EssModeling/Acuity.EssModeling.csproj --verbosity quiet

echo "Performing deep clean (removing bin/obj)..."
rm -rf Acuity.EssModeling/bin Acuity.EssModeling/obj

echo "Building project..."
TMPDIR=/tmp dotnet build Acuity.EssModeling/Acuity.EssModeling.csproj --verbosity minimal

if [ $? -ne 0 ]; then
    echo "Build failed. Exiting."
    exit 1
fi

echo "----------------------------------------"
echo "Starting ESS Modeling (Port 6800)..."
TMPDIR=/tmp dotnet run --project Acuity.EssModeling/Acuity.EssModeling.csproj &
APP_PID=$!

echo "Waiting for services to initialize..."
sleep 5

echo "Launching browser..."
open "http://localhost:6800"

echo "----------------------------------------"
echo "ESS Modeling: http://localhost:6800"
echo "Press Ctrl+C to stop."
echo "----------------------------------------"

# Wait for user to stop the script
wait
