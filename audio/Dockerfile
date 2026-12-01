# Audio engine only. Multi-arch (amd64 + arm64). Holds no data: the API owns
# stations and tells this container what to run.
FROM savonet/liquidsoap:v2.4.6-minimal
COPY radio.liq /radio/radio.liq
EXPOSE 8000 8001
CMD ["/radio/radio.liq"]
